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
    public static readonly string[] Extensions = [".pst", ".ost", ".mbox"];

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

    /// <summary>
    /// The files to scan: every enabled entry expanded, without duplicates, minus the files of disabled entries (a disabled
    /// file, or every file of a disabled folder, even when an enabled folder above it holds it).
    /// </summary>
    public static IReadOnlyList<string> FilesToScan(IEnumerable<SourceEntry> entries) => Expand(entries).Files;

    /// <summary><see cref="FilesToScan"/> plus the files found under each entry (each entry walked once).</summary>
    public static (IReadOnlyList<string> Files, IReadOnlyDictionary<string, IReadOnlyList<string>> PerEntry) Expand(IEnumerable<SourceEntry> entries)
    {
        var list = entries.ToList();
        var per = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in list) per.TryAdd(e.Path, FilesOf(e.Path));
        var disabled = list.Where(e => !e.Enabled)
            .SelectMany(e => per[e.Path])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var files = list.Where(e => e.Enabled)
            .SelectMany(e => per[e.Path])
            .Where(f => !disabled.Contains(f))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return (files, per);
    }

    /// <summary>Every listed source path and every source file already scanned (table <c>sources</c>).</summary>
    public static IReadOnlyList<string> AllPaths(Repository repo) =>
        Load(repo).Select(e => e.Path).Concat(repo.GetSources().Select(s => s.Path))
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Folders the app must never write into: each listed folder, the folder of each listed file, the folder of every
    /// source already scanned (table <c>sources</c>), plus any extra folders given (e.g. <c>MAILVAULT_SOURCE</c>).
    /// Only the workspace folder itself is left out (a .pst kept directly in it must not lock the workspace); a source
    /// folder below the workspace, or holding it, stays protected.
    /// </summary>
    public static IReadOnlyList<string> ProtectedRoots(Repository repo, IEnumerable<string>? extra = null)
    {
        var roots = new List<string>();
        foreach (var e in Load(repo))
            // a folder that is not reachable now (drive unplugged) is still that folder, not the one above it
            roots.Add(Directory.Exists(e.Path) || !IsMailFile(e.Path) ? e.Path : System.IO.Path.GetDirectoryName(e.Path) ?? e.Path);
        foreach (var s in repo.GetSources())
            if (System.IO.Path.GetDirectoryName(s.Path) is { Length: > 0 } dir) roots.Add(dir);
        roots.AddRange(extra ?? []);
        // The workspace is the app's own area: a source file kept directly in it does not make the workspace read-only.
        var workspace = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(repo.Db.Path)) ?? "";
        return roots.Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => System.IO.Path.GetFullPath(r))
            .Where(r => workspace.Length == 0 || !SameFolder(r, workspace))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool SameFolder(string a, string b) => string.Equals(
        System.IO.Path.TrimEndingDirectorySeparator(a), System.IO.Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase);
}
