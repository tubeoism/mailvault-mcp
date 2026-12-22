namespace MailVault.Core;

/// <summary>Workspace layout and the guard that keeps every write away from the read-only source folder.</summary>
public sealed class Workspace
{
    /// <summary>Default workspace for a new installation: <c>Documents\mailvault-mcp</c>.</summary>
    public static string DefaultRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), UserSettingsFile.FolderName);

    /// <summary>
    /// Workspace used when none is given: <c>--workspace</c> is handled by the caller, then <c>MAILVAULT_WORKSPACE</c>, the
    /// folder the desktop app saved, and finally <see cref="DefaultRoot"/> — but only when nothing was saved: a settings file
    /// that cannot be read is an error, never a silent switch to an empty workspace.
    /// </summary>
    /// <exception cref="InvalidOperationException">The settings file exists but the folder cannot be read from it.</exception>
    public static string ResolveDefault(UserSettingsFile? settings = null)
    {
        var env = Environment.GetEnvironmentVariable("MAILVAULT_WORKSPACE");
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
        var file = settings ?? UserSettingsFile.Current();
        if (file.ReadWorkspaceFolder() is { } saved) return saved;
        if (file.Problem() is { } problem)
            throw new InvalidOperationException($"Cannot read the workspace folder from {file.Path}: {problem}. " +
                "Open the Mail Vault app to choose the workspace again, or pass --workspace <folder>.");
        return DefaultRoot;
    }

    public string Root { get; }
    public string DatabasePath => Path.Combine(Root, Data.StateDatabase.FileName);
    public string StoreRoot => Path.Combine(Root, "store");
    public string OutputRoot => Path.Combine(Root, "Output");
    public string LogsRoot => Path.Combine(Root, "logs");

    public Workspace(string root, IEnumerable<string>? protectedSourceFolders = null)
    {
        Root = Path.GetFullPath(root);
        foreach (var src in protectedSourceFolders ?? [])
            WorkspaceGuard.EnsureOutsideSource(Root, src);
    }

    public void EnsureCreated()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(StoreRoot);
        Directory.CreateDirectory(LogsRoot);
        MigrateLegacyDatabase();
    }

    /// <summary>Workspaces created before the rename used "distill_state.db"; adopt it (and its WAL files) once.</summary>
    private void MigrateLegacyDatabase()
    {
        const string legacy = "distill_state.db";
        var oldPath = Path.Combine(Root, legacy);
        if (!File.Exists(oldPath) || File.Exists(DatabasePath)) return;
        File.Move(oldPath, DatabasePath);
        foreach (var suffix in new[] { "-wal", "-shm" })
            if (File.Exists(oldPath + suffix)) File.Move(oldPath + suffix, DatabasePath + suffix);
    }

    public string Resolve(string relative) => Path.GetFullPath(Path.Combine(Root, relative));

    public void Log(string category, string message)
    {
        try
        {
            Directory.CreateDirectory(LogsRoot);
            var file = Path.Combine(LogsRoot, $"{category}_{DateTime.Now:yyyyMMdd}.log");
            if (!File.Exists(file)) PruneLogs();   // once a day per category
            File.AppendAllText(file,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch (IOException) { }
    }

    /// <summary>Days a log file is kept (logs hold folder names and error messages from the archive, so they do not pile up).</summary>
    public const int LogDays = 90;

    private void PruneLogs()
    {
        var cutoff = DateTime.UtcNow.AddDays(-LogDays);
        foreach (var f in new DirectoryInfo(LogsRoot).EnumerateFiles("*.log"))
            if (f.LastWriteTimeUtc < cutoff)
                try { f.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

public static class WorkspaceGuard
{
    /// <summary>
    /// Throws when <paramref name="target"/> equals or lies inside <paramref name="sourceFolder"/>, as written or once links
    /// (junctions, symbolic links) are followed.
    /// </summary>
    public static void EnsureOutsideSource(string target, string sourceFolder)
    {
        if (string.IsNullOrWhiteSpace(sourceFolder)) return;
        if (IsInside(target, sourceFolder) || IsInside(RealPath(target), RealPath(sourceFolder)))
            throw new InvalidOperationException(
                $"Thư mục làm việc/xuất '{target}' không được nằm trong thư mục nguồn chỉ-đọc '{sourceFolder}'.");
    }

    /// <summary>Throws when <paramref name="target"/> is inside any of <paramref name="sourceFolders"/>.</summary>
    public static void EnsureOutsideSources(string target, IEnumerable<string> sourceFolders)
    {
        foreach (var s in sourceFolders) EnsureOutsideSource(target, s);
    }

    /// <summary>
    /// The full path with every link on the way (not only the last part) replaced by what it points to. Parts that do not
    /// exist yet are kept as they are.
    /// </summary>
    public static string RealPath(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal) && full.Length > 6 && full[5] == ':') full = full[4..];   // \\?\C:\x is C:\x
        for (var hops = 0; hops < 32; hops++)   // links can point at links; a loop ends here
        {
            var next = FollowFirstLink(full);
            if (next is null) break;
            full = next;
        }
        return full;
    }

    private static string? FollowFirstLink(string full)
    {
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root)) return null;
        var current = root;
        var parts = full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            var parent = current;
            current = Path.Combine(current, parts[i]);
            if (LinkTarget(current) is not { } target) continue;
            return Path.GetFullPath(Path.Combine([Path.Combine(parent, target), .. parts[(i + 1)..]]));
        }
        return null;
    }

    /// <summary>Where a junction or symbolic link points; null for anything else (cloud placeholders are ordinary files).</summary>
    internal static string? LinkTarget(string path)
    {
        try { return new DirectoryInfo(path).LinkTarget; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Compares the paths as written; cheap enough for every file. <see cref="EnsureOutsideSource"/> also follows links.</summary>
    public static bool IsInside(string path, string folder)
    {
        var p = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var f = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return p.StartsWith(f, StringComparison.OrdinalIgnoreCase);
    }
}
