using System.Globalization;
using MailVault.Core.Data;

namespace MailVault.Core.Setup;

/// <summary>One workspace setting an agent or the desktop app may read and change (stored in the <c>settings</c> table).</summary>
/// <param name="Key">Namespaced key, e.g. <c>firm.name</c>.</param>
/// <param name="Kind">text, multiline, int, bool, choice, list (comma-separated subset of the choices) or path.</param>
/// <param name="Default">Value used while the key is not stored.</param>
/// <param name="Choices">Allowed values of a choice setting.</param>
public sealed record SettingDefinition(string Key, string Kind, string Default, string Description,
    int Min = 0, int Max = 0, IReadOnlyList<string>? Choices = null, int MaxLength = 200);

public sealed record SettingValue(string Key, string Value, string Default, bool IsSet, string Kind, string Description,
    IReadOnlyList<string>? Choices);

public sealed record SettingChange(string Key, string From, string To);

/// <summary>Settings read together by <see cref="WorkspaceSettings.Read"/>: one query instead of one per value.</summary>
public sealed class StoredSettings(IReadOnlyCollection<string> keys, IReadOnlyDictionary<string, string> stored)
{
    /// <summary>The stored text, or null while the key is not set. Asking for a key that was not read is a mistake in the code.</summary>
    public string? Stored(string key) => keys.Contains(key) ? stored.GetValueOrDefault(key)
        : throw new InvalidOperationException($"Setting '{key}' was not read.");

    /// <summary>The stored value or the default of the definition.</summary>
    public string Get(string key)
    {
        var def = WorkspaceSettings.Find(key);
        return Stored(def.Key) ?? def.Default;
    }

    public bool GetBool(string key) => Get(key) == "true";

    public int GetInt(string key) => int.TryParse(Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
        ? n : int.Parse(WorkspaceSettings.Find(key).Default, CultureInfo.InvariantCulture);

    public IReadOnlyList<string> GetList(string key) =>
        Get(key).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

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
    /// <summary>Holding a whole thread: <c>all</c> its emails (default) or only the ones whose decision is KEEP (or not decided yet).</summary>
    public const string HoldThreadScope = "holds.thread_scope";
    /// <summary>Scoring also asks for the thread insight (one read instead of two).</summary>
    public const string CombineInsights = "ai.combine_insights";

    // Unattended runs (mailvault-start skill, a scheduled task in the AI tool): what they may do and when they stop.
    public const string AutorunEnabled = "autorun.enabled";
    public const string AutorunTasks = "autorun.tasks";
    public const string AutorunMaxWindowPercent = "autorun.max_window_percent";
    public const string AutorunWeeklyReservePercent = "autorun.weekly_reserve_percent";
    public const string AutorunMaxMinutes = "autorun.max_minutes";
    public const string AutorunMaxAgents = "autorun.max_agents";

    /// <summary>Work an unattended run may do: AI scoring, the insight pass, attachment text and meaning vectors (local jobs).</summary>
    public static readonly IReadOnlyList<string> AutorunTaskChoices = ["analysis", "insights", "attachments", "embed"];

    /// <summary>Custom meaning of score <paramref name="score"/> (1–5) for the AI; empty = built-in wording.</summary>
    public static string RubricLevel(int score) => $"ai.rubric.level{score}";

    public static IReadOnlyList<SettingDefinition> All { get; } =
    [
        new(FirmName, "text", "", "Name of the firm/organisation that owns the archive (used in profiles and reports).", MaxLength: 120),
        new(Language, "choice", "vi", "Main language for AI summaries, profiles and answers.", Choices: ["vi", "en"]),
        new(Threshold, "int", "3", "KEEP threshold: an email scored >= threshold (1-5) is kept. Changing it recomputes every AI disposition.", Min: 1, Max: 5),
        new(PurgeEnabled, "bool", "true", "Allow purge_deleted to delete the workspace .eml copies of DELETE emails. false keeps them as a cold tier."),
        new(SemanticModelDir, "path", "", "Folder of another local sentence-embedding model (ONNX + tokenizer.json) for search by meaning. Empty = the multilingual-e5-small model shipped with the app.", MaxLength: 260),
        .. Enumerable.Range(1, 5).Select(i => new SettingDefinition(RubricLevel(i), "text", "",
            $"Custom meaning of retention score {i} for the AI (empty = built-in wording). Changing it changes the prompt version; re-score with reanalyze_threads.",
            MaxLength: 400)),
        new(RubricExtra, "multiline", "",
            "Extra scoring criteria for the AI, in plain words (e.g. 'Emails with signed tax filings score 5'). Empty = none.", MaxLength: 1500),
        new(HoldThreadScope, "choice", "all",
            "Holding a whole thread: all = every email of it, now and later (safest); keep = only its emails decided KEEP or not decided yet, at the time they are added.",
            Choices: ["all", "keep"]),
        new(CombineInsights, "bool", "true",
            "Scoring (claim_threads/submit_analysis) also asks for the thread insight, so a kept thread is read once instead of twice. false = insights only in their own pass (claim_insights)."),
        new(AttachmentMaxMb, "int", "25", "Attachments larger than this (MB) are not read for text (recorded as too_large).", Min: 1, Max: 500),
        new(AutorunEnabled, "bool", "false", "Unattended runs (scheduled by the mailvault-start skill) may work on this workspace. false = a scheduled run stops at once."),
        new(AutorunTasks, "list", "analysis,insights", "What an unattended run may do, in order: analysis (AI scoring), insights (knowledge pass), attachments (attachment text job), embed (meaning vectors job).",
            Choices: AutorunTaskChoices),
        new(AutorunMaxWindowPercent, "int", "70", "An unattended run starts and continues only while the AI tool's current usage window (e.g. 5-hour limit) is below this percent.", Min: 10, Max: 95),
        new(AutorunWeeklyReservePercent, "int", "20", "Weekly usage an unattended run leaves for the user (it stops at 100 minus this percent); ignored in the last 12 hours before the weekly reset.", Min: 0, Max: 80),
        new(AutorunMaxMinutes, "int", "60", "Longest unattended run, in minutes.", Min: 10, Max: 240),
        new(AutorunMaxAgents, "int", "3", "Most subagents an unattended run uses at once (the workspace has one writer).", Min: 1, Max: 3),
    ];

    public static SettingDefinition Find(string key) =>
        All.FirstOrDefault(d => string.Equals(d.Key, key?.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException($"Unknown setting '{key}'. Known: {string.Join(", ", All.Select(d => d.Key))}.");

    /// <summary>Reads several settings in one query; ask the result for each of them.</summary>
    public static StoredSettings Read(Repository repo, params IReadOnlyCollection<string> keys) => new(keys, repo.GetSettings(keys));

    public static string Get(Repository repo, string key) => Read(repo, Find(key).Key).Get(key);

    public static bool GetBool(Repository repo, string key) => Read(repo, Find(key).Key).GetBool(key);

    public static int GetInt(Repository repo, string key) => Read(repo, Find(key).Key).GetInt(key);

    public static IReadOnlyList<SettingValue> GetAll(Repository repo)
    {
        var values = Read(repo, [.. All.Select(d => d.Key)]);
        return All.Select(d => new SettingValue(d.Key, values.Get(d.Key), d.Default, values.Stored(d.Key) is not null, d.Kind, d.Description, d.Choices)).ToList();
    }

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
            case "list":
            {
                var items = new List<string>();
                foreach (var part in v.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var c = def.Choices!.FirstOrDefault(x => string.Equals(x, part, StringComparison.OrdinalIgnoreCase))
                            ?? throw new ArgumentException($"{def.Key}: '{part}' is not one of {string.Join(", ", def.Choices!)}.");
                    if (!items.Contains(c)) items.Add(c);
                }
                return string.Join(",", items);
            }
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
        var current = Read(repo, [.. requested.Keys.Select(k => Find(k).Key)]);
        var changes = new List<SettingChange>();
        foreach (var (key, value) in requested)
        {
            var def = Find(key);
            var to = Normalize(def, value);
            var from = current.Get(def.Key);
            if (changes.Any(c => c.Key == def.Key)) throw new ArgumentException($"{def.Key} is given twice.");
            if (from != to) changes.Add(new SettingChange(def.Key, from, to));
        }
        return changes;
    }
}
