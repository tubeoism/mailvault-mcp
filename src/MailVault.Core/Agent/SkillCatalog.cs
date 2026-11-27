using System.Reflection;
using System.Text;

namespace MailVault.Core.Agent;

/// <summary>One guided skill: <c>SKILL.md</c> (YAML front matter + instructions) and its reference files.</summary>
/// <param name="Files">Relative path (forward slashes, e.g. <c>SKILL.md</c>, <c>references/x.md</c>) → content.</param>
public sealed record SkillDoc(string Name, string Description, IReadOnlyDictionary<string, string> Files)
{
    public const string MainFile = "SKILL.md";

    /// <summary>The instructions of SKILL.md without the front matter.</summary>
    public string Body => SkillCatalog.StripFrontMatter(Files[MainFile]);

    /// <summary>Instructions followed by every reference file, for clients without a skill system (MCP prompt / resource).</summary>
    public string FullText()
    {
        var sb = new StringBuilder(Body.TrimEnd());
        foreach (var (path, text) in Files.Where(f => f.Key != MainFile).OrderBy(f => f.Key, StringComparer.Ordinal))
            sb.Append("\n\n---\n<!-- ").Append(path).Append(" -->\n\n").Append(text.TrimEnd());
        return sb.Append('\n').ToString();
    }
}

/// <summary>
/// The guided skills shipped with Mail Vault. The single source is the <c>skills/</c> folder of the repository, embedded in
/// this assembly, so the MCP prompts/resources, the Claude Code install and the Claude Desktop packages are always identical.
/// </summary>
public static class SkillCatalog
{
    private const string Prefix = "skills/";
    private static readonly Lazy<IReadOnlyList<SkillDoc>> Loaded = new(Load);

    public static IReadOnlyList<SkillDoc> All => Loaded.Value;

    public static SkillDoc? Find(string name) =>
        All.FirstOrDefault(s => string.Equals(s.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyList<SkillDoc> Load()
    {
        var asm = typeof(SkillCatalog).Assembly;
        var files = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var res in asm.GetManifestResourceNames())
        {
            var path = res.Replace('\\', '/');
            if (!path.StartsWith(Prefix, StringComparison.Ordinal)) continue;
            var rest = path[Prefix.Length..];
            var slash = rest.IndexOf('/');
            if (slash <= 0) continue;
            var folder = rest[..slash];
            using var s = asm.GetManifestResourceStream(res)!;
            using var r = new StreamReader(s, Encoding.UTF8);
            var text = r.ReadToEnd().Replace("\r\n", "\n");
            (files.TryGetValue(folder, out var d) ? d : files[folder] = new(StringComparer.Ordinal))[rest[(slash + 1)..]] = text;
        }
        return files.Where(f => f.Value.ContainsKey(SkillDoc.MainFile))
            .Select(f =>
            {
                var meta = ParseFrontMatter(f.Value[SkillDoc.MainFile]);
                var name = meta.GetValueOrDefault("name") ?? f.Key;
                if (name != f.Key) throw new InvalidOperationException($"Skill folder '{f.Key}' declares name '{name}'.");
                return new SkillDoc(name, meta.GetValueOrDefault("description") ?? "", f.Value);
            })
            .OrderBy(s => s.Name, StringComparer.Ordinal).ToList();
    }

    internal static Dictionary<string, string> ParseFrontMatter(string text)
    {
        var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lines = text.Replace("\r\n", "\n").Split('\n');
        if (lines.Length == 0 || lines[0].Trim() != "---") return meta;
        for (int i = 1; i < lines.Length && lines[i].Trim() != "---"; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon > 0) meta[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
        }
        return meta;
    }

    internal static string StripFrontMatter(string text)
    {
        var t = text.Replace("\r\n", "\n");
        if (!t.StartsWith("---\n", StringComparison.Ordinal)) return t;
        var end = t.IndexOf("\n---", 4, StringComparison.Ordinal);
        if (end < 0) return t;
        var after = t.IndexOf('\n', end + 4);
        return after < 0 ? "" : t[(after + 1)..].TrimStart('\n');
    }
}
