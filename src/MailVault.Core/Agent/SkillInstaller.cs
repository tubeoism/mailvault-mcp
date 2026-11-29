using System.IO.Compression;
using System.Text;

namespace MailVault.Core.Agent;

public sealed record SkillStatus(string Name, McpInstallState State, string Folder);

public sealed record SkillInstallResult(IReadOnlyList<string> Written, IReadOnlyList<string> Backups, string? Error = null)
{
    public bool Changed => Written.Count > 0;
}

/// <summary>
/// Installs the guided skills where the AI tools read them:
/// <list type="bullet">
/// <item>Claude Code: <c>~/.claude/skills/&lt;name&gt;/</c> (only the <c>mailvault-*</c> folders are ever touched; a folder
/// that is already identical is not rewritten; a differing one is copied to <c>~/.claude/skills/.mailvault-backups/</c> first).</item>
/// <item>Claude Code / Claude Desktop (Code tab): one plugin <c>mailvault</c> holding every skill and the MCP server, in a
/// local marketplace (<see cref="ExportPlugin"/>, <see cref="SkillPlugin"/>).</item>
/// <item>Claude Desktop chat: one <c>&lt;name&gt;.zip</c> per skill for Settings → Capabilities → Skills (uploaded by the user);
/// the chat does not take plugins, so these packages are still produced.</item>
/// </list>
/// Antigravity has no skill folder: it gets the same text as MCP prompts and <c>mailvault://guide/…</c> resources.
/// </summary>
public sealed class SkillInstaller(string userProfile, IReadOnlyList<SkillDoc>? skills = null)
{
    public const string NamePrefix = "mailvault-";
    private readonly IReadOnlyList<SkillDoc> _skills = skills ?? SkillCatalog.All;

    public static SkillInstaller Current() => new(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    public string ClaudeDir => Path.Combine(userProfile, ".claude");
    public string SkillsRoot => Path.Combine(ClaudeDir, "skills");
    public string BackupRoot => Path.Combine(SkillsRoot, ".mailvault-backups");

    public IReadOnlyList<SkillDoc> Skills => _skills;

    /// <summary>NotDetected = Claude Code has never run for this user (no ~/.claude).</summary>
    public IReadOnlyList<SkillStatus> Inspect() => _skills.Select(s =>
    {
        var folder = Path.Combine(SkillsRoot, s.Name);
        var state = !Directory.Exists(ClaudeDir) ? McpInstallState.NotDetected
            : !File.Exists(Path.Combine(folder, SkillDoc.MainFile)) ? McpInstallState.Missing
            : Same(folder, s) ? McpInstallState.UpToDate : McpInstallState.Outdated;
        return new SkillStatus(s.Name, state, folder);
    }).ToList();

    public McpInstallState OverallState()
    {
        var st = Inspect();
        return st.Count == 0 ? McpInstallState.Missing
            : st.All(s => s.State == McpInstallState.UpToDate) ? McpInstallState.UpToDate
            : st.Any(s => s.State == McpInstallState.NotDetected) ? McpInstallState.NotDetected
            : st.Any(s => s.State == McpInstallState.Outdated) ? McpInstallState.Outdated : McpInstallState.Missing;
    }

    /// <summary>Writes every skill into Claude Code's skills folder (creates it when Claude Code is present).</summary>
    public SkillInstallResult InstallClaudeCode()
    {
        var written = new List<string>();
        var backups = new List<string>();
        try
        {
            if (!Directory.Exists(ClaudeDir)) return new SkillInstallResult([], [], "Claude Code was not found (no ~/.claude folder).");
            foreach (var s in _skills)
            {
                if (!s.Name.StartsWith(NamePrefix, StringComparison.Ordinal)) throw new InvalidOperationException($"Refusing to write skill '{s.Name}'.");
                var folder = Path.Combine(SkillsRoot, s.Name);
                if (Directory.Exists(folder) && Same(folder, s)) continue;
                if (Directory.Exists(folder))
                {
                    var backup = Path.Combine(BackupRoot, $"{s.Name}-{DateTime.Now:yyyyMMdd_HHmmss}");
                    CopyDirectory(folder, backup);
                    backups.Add(backup);
                    foreach (var stale in Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
                                 .Where(f => !s.Files.ContainsKey(Rel(folder, f))))
                        File.Delete(stale);
                }
                foreach (var (rel, text) in s.Files)
                {
                    var target = Path.Combine(folder, rel.Replace('/', Path.DirectorySeparatorChar));
                    if (File.Exists(target) && Normalize(File.ReadAllText(target)) == text) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    var tmp = target + ".tmp";
                    File.WriteAllText(tmp, text, new UTF8Encoding(false));
                    File.Move(tmp, target, overwrite: true);
                }
                written.Add(folder);
            }
            return new SkillInstallResult(written, backups);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new SkillInstallResult(written, backups, ex.Message);
        }
    }

    /// <summary>One zip per skill (<c>&lt;name&gt;/SKILL.md …</c>) in <paramref name="folder"/>, for upload into Claude Desktop.</summary>
    public IReadOnlyList<string> ExportPackages(string folder)
    {
        Directory.CreateDirectory(folder);
        var paths = new List<string>();
        foreach (var s in _skills)
        {
            var zip = Path.Combine(folder, s.Name + ".zip");
            var tmp = zip + ".tmp";
            using (var fs = File.Create(tmp))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
                foreach (var (rel, text) in s.Files.OrderBy(f => f.Key, StringComparer.Ordinal))
                {
                    var entry = archive.CreateEntry($"{s.Name}/{rel}", CompressionLevel.Optimal);
                    using var w = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                    w.Write(text);
                }
            File.Move(tmp, zip, overwrite: true);
            paths.Add(zip);
        }
        return paths;
    }

    /// <summary>
    /// The <c>mailvault</c> plugin (all skills + <paramref name="server"/> as <c>.mcp.json</c>) in a local marketplace under
    /// <paramref name="folder"/>; <paramref name="server"/> null = skills only.
    /// </summary>
    public PluginExportResult ExportPlugin(string folder, McpServerSpec? server, string? version = null) =>
        SkillPlugin.Export(folder, _skills, server, version);

    private static bool Same(string folder, SkillDoc s)
    {
        var present = Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(f => Rel(folder, f)).ToHashSet(StringComparer.Ordinal);
        return present.SetEquals(s.Files.Keys)
               && s.Files.All(f => Normalize(File.ReadAllText(Path.Combine(folder, f.Key.Replace('/', Path.DirectorySeparatorChar)))) == f.Value);
    }

    private static string Rel(string root, string file) => Path.GetRelativePath(root, file).Replace('\\', '/');

    private static string Normalize(string s) => s.Replace("\r\n", "\n");

    private static void CopyDirectory(string from, string to)
    {
        foreach (var f in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, f));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(f, target, overwrite: true);
        }
    }
}
