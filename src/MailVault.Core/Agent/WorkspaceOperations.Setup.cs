using MailVault.Core.Setup;

namespace MailVault.Core.Agent;

/// <summary>Guided setup: where the workspace stands, its settings (two-phase writes) and the user's setup decisions.</summary>
public sealed partial class WorkspaceOperations
{
    /// <summary>Tokens of previewed writes; one set per server process.</summary>
    public ConfirmTokens Confirmations { get; } = new();

    public ToolResult SetupStatus()
    {
        var report = Setup.SetupStatus.Compute(repo);
        var next = new List<string>();
        if (report.Next is { } n)
            next.Add($"Next step: '{n.Id}' ({n.Title}) — {n.Detail} Follow the {n.Skill} skill; tools: {string.Join(", ", n.Tools)}.");
        else
            next.Add("Setup is complete. Offer to analyse new mail (mailvault-curate), review, export, or answer questions from the archive.");
        var warnings = report.Steps.Where(s => s.State == SetupStepState.Attention).Select(s => $"{s.Title}: {s.Detail}").ToList();
        return new ToolResult(new { report.Done, report.Total, report.Complete, Next = report.Next?.Id, report.Steps,
            Settings = WorkspaceSettings.GetAll(repo).Select(v => new { v.Key, v.Value, v.IsSet }) }, warnings, next);
    }

    /// <summary>
    /// Changes settings in two phases: without <paramref name="confirmToken"/> it validates and returns the preview and a token;
    /// with the token (same changes) it applies them in one go and records each in the audit log.
    /// </summary>
    public ToolResult UpdateSettings(IReadOnlyDictionary<string, string?> changes, string? confirmToken)
    {
        // a folder is looked at while the change is validated, so already for the preview: check where it points first
        foreach (var (key, value) in changes)
            if (!string.IsNullOrWhiteSpace(value) && WorkspaceSettings.Find(key) is { Kind: "path" } def && value.Trim() != WorkspaceSettings.Get(repo, def.Key))
                AgentPath(value, output: false);
        var diff = WorkspaceSettings.Diff(repo, changes);
        if (diff.Count == 0) return new ToolResult(new { Changed = 0 }, NextSteps: ["Nothing to change: every value is already set."]);
        var payload = diff.Select(d => new { d.Key, d.To }).ToList();
        if (string.IsNullOrWhiteSpace(confirmToken))
        {
            var token = Confirmations.Issue("update_settings", payload);
            var warnings = new List<string>();
            if (diff.Any(d => d.Key == WorkspaceSettings.Threshold))
                warnings.Add("Changing the threshold recomputes the AI KEEP/DELETE decision of every analysed email (manual decisions are kept).");
            if (diff.Any(d => d.Key == WorkspaceSettings.PurgeEnabled && d.To == "true"))
                warnings.Add("Enabling purge allows the workspace .eml copies of DELETE emails to be deleted after a further explicit confirmation.");
            return new ToolResult(new WritePreview("update_settings", diff, token, (int)ConfirmTokens.DefaultLifetime.TotalMinutes), warnings,
                ["Show these changes to the user. Only after they explicitly approve, call update_settings again with the same changes and this confirm_token."]);
        }
        Confirmations.Redeem(confirmToken, "update_settings", payload);
        foreach (var d in diff)
        {
            if (d.Key == WorkspaceSettings.Threshold)
                SetThreshold(int.Parse(d.To, System.Globalization.CultureInfo.InvariantCulture));   // stores, recomputes and audits
            else
            {
                repo.SetSetting(d.Key, d.To);
                repo.RecordAudit("settings.update", "setting", d.Key, $"{d.From} → {d.To}");
            }
        }
        return new ToolResult(new { Changed = diff.Count, Applied = diff }, NextSteps: ["Call get_setup_status to see what is left to set up."]);
    }

    /// <summary>Confirms (or skips / reopens) a setup decision such as the threshold or the retention policy.</summary>
    public ToolResult MarkSetupStep(string step, string state)
    {
        Setup.SetupStatus.Acknowledge(repo, step, state);
        return SetupStatus();
    }
}
