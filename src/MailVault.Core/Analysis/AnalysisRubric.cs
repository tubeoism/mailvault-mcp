using System.Security.Cryptography;
using System.Text;
using MailVault.Core.Data;
using MailVault.Core.Setup;

namespace MailVault.Core.Analysis;

/// <summary>
/// The scoring criteria the AI uses: what each score 1–5 means and any extra criteria, as set by the archive owner
/// (settings <c>ai.rubric.level1…5</c> and <c>ai.rubric.extra</c>; empty = the built-in wording).
/// </summary>
public sealed record AnalysisRubric(IReadOnlyList<string?> Levels, string? Extra)
{
    public static AnalysisRubric Default { get; } = new([null, null, null, null, null], null);

    /// <summary>Meaning of <paramref name="score"/> (1–5): the custom wording, else the built-in one.</summary>
    public string Level(int score)
    {
        var custom = score is >= 1 and <= 5 && Levels.Count >= score ? Levels[score - 1] : null;
        return string.IsNullOrWhiteSpace(custom) ? AnalysisPrompt.DefaultLevels[score - 1] : custom.Trim();
    }

    public bool IsDefault => Levels.All(string.IsNullOrWhiteSpace) && string.IsNullOrWhiteSpace(Extra);

    /// <summary>First 8 hex characters of the SHA-256 of the effective criteria.</summary>
    public string Hash
    {
        get
        {
            var text = string.Join("\n", Enumerable.Range(1, 5).Select(Level)) + "\n" + (Extra ?? "").Trim();
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..8].ToLowerInvariant();
        }
    }

    public static AnalysisRubric Load(Repository repo)
    {
        var levels = Enumerable.Range(1, 5).Select(WorkspaceSettings.RubricLevel).ToList();
        var s = WorkspaceSettings.Read(repo, [.. levels, WorkspaceSettings.RubricExtra]);
        return new([.. levels.Select(s.Stored)], s.Stored(WorkspaceSettings.RubricExtra));
    }
}
