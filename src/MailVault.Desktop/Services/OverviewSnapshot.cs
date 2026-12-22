using System.IO;
using System.Text.Json;
using MailVault.Core;
using MailVault.Core.Data;
using MailVault.Core.Setup;

namespace MailVault.Desktop.Services;

public sealed record OverviewStep(string Id, SetupStepState State, bool Required, bool CanAcknowledge);

/// <summary>
/// What the overview page shows, kept in <c>overview.json</c> next to the user settings so the page opens with the figures
/// of the last visit instead of zeros while a large database is read. Counts and step ids only — no mail data.
/// </summary>
public sealed record OverviewSnapshot(string Workspace, PipelineStats Stats, IReadOnlyList<OverviewStep> Steps, string? NextId, bool Complete)
{
    public static OverviewSnapshot Of(string workspace, SetupStatusReport report, PipelineStats stats) => new(workspace, stats,
        report.Steps.Select(s => new OverviewStep(s.Id, s.State, s.Required, s.CanAcknowledge)).ToList(), report.Next?.Id, report.Complete);

    private static string FileIn(string? folder) => Path.Combine(folder ?? UserSettingsFile.Current().Folder, "overview.json");

    /// <summary>The last figures of this workspace; null when there are none (or the file belongs to another workspace).</summary>
    public static OverviewSnapshot? Read(string workspace, string? folder = null)
    {
        try
        {
            var file = FileIn(folder);
            var last = File.Exists(file) ? JsonSerializer.Deserialize<OverviewSnapshot>(File.ReadAllText(file)) : null;
            return last is { Stats: not null, Steps: not null } && string.Equals(last.Workspace, workspace, StringComparison.OrdinalIgnoreCase) ? last : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The workspace those figures belong to, if it still holds a database: suggested when settings.json lost the folder.</summary>
    public static string? LastWorkspace(string? folder = null)
    {
        try
        {
            var file = FileIn(folder);
            if (!File.Exists(file)) return null;
            var last = JsonSerializer.Deserialize<OverviewSnapshot>(File.ReadAllText(file))?.Workspace;
            return !string.IsNullOrWhiteSpace(last) && File.Exists(Path.Combine(last, StateDatabase.FileName)) ? last : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Best effort: without it the page only starts empty.</summary>
    public void Write(string? folder = null)
    {
        try
        {
            var file = FileIn(folder);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, JsonSerializer.Serialize(this));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
