using System.Globalization;
using MailVault.Core.Data;

namespace MailVault.Core.Setup;

/// <summary>One workspace setting an agent or the desktop app may read and change (stored in the <c>settings</c> table).</summary>
/// <param name="Key">Namespaced key, e.g. <c>firm.name</c>.</param>
/// <param name="Kind">text, multiline, int, bool, choice or path.</param>
/// <param name="Default">Value used while the key is not stored.</param>
/// <param name="Choices">Allowed values of a choice setting.</param>
public sealed record SettingDefinition(string Key, string Kind, string Default, string Description,
    int Min = 0, int Max = 0, IReadOnlyList<string>? Choices = null, int MaxLength = 200);

public sealed record SettingValue(string Key, string Value, string Default, bool IsSet, string Kind, string Description,
    IReadOnlyList<string>? Choices);

public sealed record SettingChange(string Key, string From, string To);

/// <summary>
/// The typed catalogue of workspace settings. Only keys listed here can be changed through <c>update_settings</c>;
/// internal keys (thread counters, setup acknowledgements) are never exposed.
/// </summary>
public static class WorkspaceSettings
{
    public const string FirmName = "firm.name";
    public const string Language = "firm.language";
    public const string Threshold = "ai.threshold";
    public const string PurgeEnabled = "retention.purge_enabled";
    public const string AttachmentMaxMb = "attachments.max_mb";
    public const string SemanticModelDir = "semantic.model_dir";
    public const string RubricExtra = "ai.rubric.extra";

    /// <summary>Custom meaning of score <paramref name="score"/> (1–5) for the AI; empty = built-in wording.</summary>
    public static string RubricLevel(int score) => $"ai.rubric.level{score}";

    public static IReadOnlyList<SettingDefinition> All { get; } =
    [
        new(FirmName, "text", "", "Name of the firm/organisation that owns the archive (used in profiles and reports).", MaxLength: 120),
        new(Language, "choice", "vi", "Main language for AI summaries, profiles and answers.", Choices: ["vi", "en"]),
        new(Threshold, "int", "3", "KEEP threshold: an email scored >= threshold (1-5) is kept. Changing it recomputes every AI disposition.", Min: 1, Max: 5),
        new(PurgeEnabled, "bool", "true", "Allow purge_deleted to delete the workspace .eml copies of DELETE emails. false keeps them as a cold tier."),
        new(SemanticModelDir, "path", "", "Folder of a local sentence-embedding model (ONNX + tokenizer.json, e.g. multilingual-e5-small) for search by meaning. Empty = keyword search only.", MaxLength: 260),
        .. Enumerable.Range(1, 5).Select(i => new SettingDefinition(RubricLevel(i), "text", "",
            $"Custom meaning of retention score {i} for the AI (empty = built-in wording). Changing it changes the prompt version; re-score with reanalyze_threads.",
            MaxLength: 400)),
        new(RubricExtra, "multiline", "",
            "Extra scoring criteria for the AI, in plain words (e.g. 'Emails with signed tax filings score 5'). Empty = none.", MaxLength: 1500),
        new(AttachmentMaxMb, "int", "25", "Attachments larger than this (MB) are not read for text (recorded as too_large).", Min: 1, Max: 500),
    ];

    public static SettingDefinition Find(string key) =>
        All.FirstOrDefault(d => string.Equals(d.Key, key?.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException($"Unknown setting '{key}'. Known: {string.Join(", ", All.Select(d => d.Key))}.");

    public static string Get(Repository repo, string key)
    {
        var def = Find(key);
        return repo.GetSetting(def.Key) ?? def.Default;
    }

    public static bool GetBool(Repository repo, string key) => Get(repo, key) == "true";

    public static IReadOnlyList<SettingValue> GetAll(Repository repo) => All.Select(d =>
    {
        var stored = repo.GetSetting(d.Key);
        return new SettingValue(d.Key, stored ?? d.Default, d.Default, stored is not null, d.Kind, d.Description, d.Choices);
    }).ToList();

    /// <summary>Validates <paramref name="value"/> for the setting and returns its canonical text; throws <see cref="ArgumentException"/>.</summary>
    public static string Normalize(SettingDefinition def, string? value)
    {
        var v = (value ?? "").Trim();
        switch (def.Kind)
        {
            case "int":
                if (!int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n < def.Min || n > def.Max)
                    throw new ArgumentException($"{def.Key} must be a whole number {def.Min}-{def.Max}.");
                return n.ToString(CultureInfo.InvariantCulture);
            case "bool":
                return v.ToLowerInvariant() switch
                {
                    "true" or "1" or "yes" or "on" => "true",
                    "false" or "0" or "no" or "off" => "false",
                    _ => throw new ArgumentException($"{def.Key} must be true or false."),
                };
            case "choice":
                return def.Choices!.FirstOrDefault(c => string.Equals(c, v, StringComparison.OrdinalIgnoreCase))
                       ?? throw new ArgumentException($"{def.Key} must be one of: {string.Join(", ", def.Choices!)}.");
            case "path":
                if (v.Length == 0) return v;
                if (v.Length > def.MaxLength) throw new ArgumentException($"{def.Key} is longer than {def.MaxLength} characters.");
                Semantic.OnnxEmbeddingProvider.Locate(v);   // throws with the reason when the folder is not a usable model
                return Path.GetFullPath(v);
            case "multiline":
                if (v.Length > def.MaxLength) throw new ArgumentException($"{def.Key} is longer than {def.MaxLength} characters.");
                if (v.Any(ch => char.IsControl(ch) && ch is not '\n' and not '\r' and not '\t'))
                    throw new ArgumentException($"{def.Key} contains control characters.");
                return v.Replace("\r\n", "\n");
            default:
                if (v.Length > def.MaxLength) throw new ArgumentException($"{def.Key} is longer than {def.MaxLength} characters.");
                if (v.Any(char.IsControl)) throw new ArgumentException($"{def.Key} must be a single line of text.");
                return v;
        }
    }

    /// <summary>The changes that <paramref name="requested"/> would make (unchanged values are dropped). Validates everything first.</summary>
    public static IReadOnlyList<SettingChange> Diff(Repository repo, IReadOnlyDictionary<string, string?> requested)
    {
        if (requested.Count == 0) throw new ArgumentException("No settings given.");
        var changes = new List<SettingChange>();
        foreach (var (key, value) in requested)
        {
            var def = Find(key);
            var to = Normalize(def, value);
            var from = Get(repo, def.Key);
            if (changes.Any(c => c.Key == def.Key)) throw new ArgumentException($"{def.Key} is given twice.");
            if (from != to) changes.Add(new SettingChange(def.Key, from, to));
        }
        return changes;
    }
}
