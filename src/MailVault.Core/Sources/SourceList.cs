using System.Text.Json;
using MailVault.Core.Data;

namespace MailVault.Core.Sources;

/// <summary>One entry of the source list: a single .pst/.ost file, or a folder searched with its sub-folders.</summary>
/// <param name="Enabled">Unticked entries stay in the list (and stay protected) but are not scanned.</param>
public sealed record SourceEntry(string Path, bool Enabled = true)
{
    public bool IsFolder => Directory.Exists(Path);
}

/// <summary>
/// The archive's source list, kept in the workspace database (setting <c>sources.paths</c>) so the desktop app and the
/// MCP server scan the same files. Every folder named here, and the folder of every file, is read-only for the app:
/// nothing (workspace, exports, evidence packs) may be written inside it — see <see cref="ProtectedRoots"/>.
/// </summary>
public static class SourceList
{
    public const string SettingKey = "sources.paths";
    public static readonly string[] Extensions = [".pst", ".ost"];

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    public static IReadOnlyList<SourceEntry> Load(Repository repo)
    {
        var raw = repo.GetSetting(SettingKey);
        if (string.IsNullOrWhiteSpace(raw)) return [];
        try { return JsonSerializer.Deserialize<List<SourceEntry>>(raw, Json) ?? []; }
        catch (JsonException) { return []; }
    }

    /// <summary>Saves the list (full paths, duplicates removed) and audits the change.</summary>
    public static IReadOnlyList<SourceEntry> Save(Repository repo, IEnumerable<SourceEntry> entries)
    {
        var list = entries
            .Where(e => !string.IsNullOrWhiteSpace(e.Path))
            .Select(e => e with { Path = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(e.Path.Trim())) })
            .DistinctBy(e => e.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var text = JsonSerializer.Serialize(list, Json);
        if (repo.GetSetting(SettingKey) == text) return list;
        repo.SetSetting(SettingKey, text);
        repo.RecordAudit("sources.update", "setting", SettingKey,
            $"{list.Count(e => e.Enabled)} enabled / {list.Count} entries");
        return list;
    }

    /// <summary>True when the path is a .pst or .ost file name.</summary>
    public static bool IsMailFile(string path) =>
        Extensions.Any(x => path.EndsWith(x, StringComparison.OrdinalIgnoreCase));

    /// <summary>The .pst/.ost files of one entry: the file itself, or every such file in the folder and its sub-folders.</summary>
    public static IReadOnlyList<string> FilesOf(string path)
    {
        if (Directory.Exists(path))
        {
            try
            {
                return Directory.EnumerateFiles(path, "*.*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                    .Where(IsMailFile)
                    .Order(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
        }
        return File.Exists(path) && IsMailFile(path) ? [System.IO.Path.GetFullPath(path)] : [];
    }

    /// <summary>The files to scan: every enabled entry expanded, without duplicates, minus files listed as disabled entries.</summary>
    public static IReadOnlyList<string> FilesToScan(IEnumerable<SourceEntry> entries)
    {
        var list = entries.ToList();
        var disabledFiles = list.Where(e => !e.Enabled && !e.IsFolder)
            .Select(e => System.IO.Path.GetFullPath(e.Path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return list.Where(e => e.Enabled)
            .SelectMany(e => FilesOf(e.Path))
            .Where(f => !disabledFiles.Contains(f))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Folders the app must never write into: each listed folder, the folder of each listed file, the folder of every
    /// source already scanned (table <c>sources</c>), plus any extra folders given (e.g. <c>MAILVAULT_SOURCE</c>).
    /// Folders inside the workspace itself are left out.
    /// </summary>
    public static IReadOnlyList<string> ProtectedRoots(Repository repo, IEnumerable<string>? extra = null)
    {
        var roots = new List<string>();
        foreach (var e in Load(repo))
            roots.Add(Directory.Exists(e.Path) ? e.Path : System.IO.Path.GetDirectoryName(e.Path) ?? e.Path);
        foreach (var s in repo.GetSources())
            if (System.IO.Path.GetDirectoryName(s.Path) is { Length: > 0 } dir) roots.Add(dir);
        roots.AddRange(extra ?? []);
        // The workspace is the app's own area: a source file kept inside it does not make the workspace read-only.
        var workspace = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(repo.Db.Path)) ?? "";
        return roots.Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => System.IO.Path.GetFullPath(r))
            .Where(r => workspace.Length == 0 || !WorkspaceGuard.IsInside(r, workspace))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
