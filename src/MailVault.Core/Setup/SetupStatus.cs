using System.Globalization;
using Dapper;
using MailVault.Core.Data;

namespace MailVault.Core.Setup;

/// <summary>done = finished; pending = still to do; attention = done but with problems; skipped = the user chose to skip an optional step.</summary>
public enum SetupStepState { Pending, Done, Attention, Skipped }

/// <param name="Id">Stable id (used by <c>mark_setup_step</c> and the desktop checklist).</param>
/// <param name="Required">false = optional; the checklist is complete without it.</param>
/// <param name="CanAcknowledge">The step is a decision rather than data: the user confirms (or skips) it explicitly.</param>
/// <param name="Skill">Guided skill that walks the user through it.</param>
/// <param name="Tools">MCP tools that do the work.</param>
public sealed record SetupStep(string Id, string Title, SetupStepState State, string Detail, bool Required, bool CanAcknowledge,
    string Skill, IReadOnlyList<string> Tools);

public sealed record SetupStatusReport(int Done, int Total, bool Complete, SetupStep? Next, IReadOnlyList<SetupStep> Steps)
{
    /// <summary>The queue counts the steps were worked out from, for a caller that shows them too (they are slow to count).</summary>
    [System.Text.Json.Serialization.JsonIgnore] public SetupQueues Queues { get; init; } = null!;
}

public sealed record SetupQueues(Knowledge.InsightProgress Insights, Attachments.AttachmentProgress Attachments, MailVault.Core.Semantic.SemanticProgress Semantic);

/// <summary>
/// Works out how far the workspace is set up. Most steps are read from the data itself (sources scanned, rules present,
/// analysis progress) so the status can never drift from reality; only decisions (threshold, retention, projects) are
/// acknowledged explicitly and stored as <c>setup.ack.&lt;step&gt;</c> settings.
/// </summary>
public static class SetupStatus
{
    public const string Firm = "firm", InternalDomains = "internal_domains", Scan = "scan", TagDomains = "tag_domains",
        Projects = "projects", Threshold = "threshold", Retention = "retention", Analysis = "analysis", SearchIndex = "search_index",
        ServiceLines = "service_lines", Insights = "insights", AttachmentText = "attachments", Semantic = "semantic";

    public const string OnboardingSkill = "mailvault-onboarding", CurateSkill = "mailvault-curate";

    /// <summary>Steps the user confirms explicitly (the others follow from the data).</summary>
    public static IReadOnlyList<string> Acknowledgeable { get; } = [Projects, ServiceLines, Threshold, Retention];

    public const string ResearchSkill = "mailvault-research", ProfileSkill = "mailvault-profile";

    private static string AckKey(string step) => "setup.ack." + step;

    public static SetupStatusReport Compute(Repository repo) => Compute(repo, repo.GetStats());

    /// <summary>Same, with statistics the caller already has (the desktop overview shows them too).</summary>
    public static SetupStatusReport Compute(Repository repo, PipelineStats stats)
    {
        using var perfScope = Diagnostics.Perf.Measure("SetupStatus.Compute");
        var rules = repo.LoadRules();
        var sources = repo.GetSources();
        int openIssues;
        using (var c = repo.Db.Open())
            openIssues = c.ExecuteScalar<int>("SELECT COUNT(*) FROM ingest_issues WHERE resolved_utc IS NULL");
        var settings = WorkspaceSettings.Read(repo, [.. Acknowledgeable.Select(AckKey), WorkspaceSettings.FirmName, WorkspaceSettings.Language,
            WorkspaceSettings.Threshold, WorkspaceSettings.PurgeEnabled, Search.SearchService.IndexSetting]);
        string? Ack(string step) => settings.Stored(AckKey(step))?.Split('|')[0];

        var steps = new List<SetupStep>();
        var firm = settings.Get(WorkspaceSettings.FirmName);
        steps.Add(new(Firm, "Firm name and language",
            firm.Length > 0 ? SetupStepState.Done : SetupStepState.Pending,
            firm.Length > 0 ? $"{firm} · language {settings.Get(WorkspaceSettings.Language)}" : "Not set.",
            true, false, OnboardingSkill, ["update_settings"]));

        steps.Add(new(InternalDomains, "Internal (own firm) email domains",
            rules.InternalDomains.Count > 0 ? SetupStepState.Done : SetupStepState.Pending,
            rules.InternalDomains.Count > 0 ? string.Join(", ", rules.InternalDomains.Select(d => d.Domain).Take(5)) : "None: every thread looks external.",
            true, false, OnboardingSkill, ["tag_participants"]));

        var failed = sources.Count(s => s.Status is "failed" or "partial");
        var running = sources.Count(s => s.Status is "pending" or "running");
        steps.Add(new(Scan, "Scan the .pst archive",
            sources.Count == 0 ? SetupStepState.Pending
            : failed > 0 || openIssues > 0 ? SetupStepState.Attention
            : running > 0 ? SetupStepState.Pending : SetupStepState.Done,
            sources.Count == 0 ? "No .pst scanned yet."
            : $"{sources.Count} file(s), {stats.Emails:N0} emails, {stats.Threads:N0} threads" +
              (failed > 0 ? $"; {failed} file(s) failed/partial" : "") + (openIssues > 0 ? $"; {openIssues} open ingest issue(s)" : "") +
              (running > 0 ? $"; {running} not finished" : ""),
            true, false, OnboardingSkill, ["start_scan", "list_sources", "get_job"]));

        var indexed = settings.Stored(Search.SearchService.IndexSetting) == Search.SearchService.IndexVersion;
        steps.Add(new(SearchIndex, "Full-text search index",
            indexed ? SetupStepState.Done : SetupStepState.Pending,
            indexed ? "Every stored email and thread is searchable; new mail is indexed as it is stored."
                    : "Emails stored before the index existed are not searchable yet: run start_reindex once (background job).",
            true, false, OnboardingSkill, ["start_reindex", "get_job"]));

        var ap = new Attachments.AttachmentService(repo, new Workspace(Path.GetDirectoryName(repo.Db.Path) ?? ".")).Progress();
        steps.Add(new(AttachmentText, "Attachment text (PDF, Word, Excel…)",
            ap.EmailsWithAttachments == 0 || ap.Pending == 0 ? SetupStepState.Done : SetupStepState.Pending,
            ap.EmailsWithAttachments == 0 ? "No stored email has attachments yet."
            : $"{ap.Scanned:N0}/{ap.EmailsWithAttachments:N0} emails with attachments read; {ap.Ok:N0} files with text, {ap.Empty:N0} without text (no OCR), {ap.Unsupported:N0} unsupported.",
            false, false, OnboardingSkill, ["start_extract_attachments", "get_job"]));

        steps.Add(new(TagDomains, "Tag client and neutral domains",
            rules.ClientDomains.Count > 0 ? SetupStepState.Done : SetupStepState.Pending,
            $"{rules.ClientDomains.Count} client rule(s), {rules.Neutral.Count} neutral; {stats.Client:N0} client threads, {stats.Internal:N0} internal.",
            true, false, OnboardingSkill, ["list_domains", "tag_participants", "start_reclassify"]));

        var projAck = Ack(Projects);
        steps.Add(new(Projects, "Projects and one-off engagements",
            rules.Projects.Count > 0 ? SetupStepState.Done : projAck == "skipped" ? SetupStepState.Skipped : projAck == "done" ? SetupStepState.Done : SetupStepState.Pending,
            rules.Projects.Count > 0 ? $"{rules.Projects.Count} project(s); {stats.Project:N0} project threads." : "None defined.",
            false, true, OnboardingSkill, ["suggest_projects", "upsert_project", "set_project_parties"]));

        var lineCount = new Knowledge.ServiceLineService(repo).Names().Count;
        var linesAck = Ack(ServiceLines);
        steps.Add(new(ServiceLines, "Service lines (practice areas)",
            lineCount > 0 ? SetupStepState.Done : linesAck == "skipped" ? SetupStepState.Skipped : linesAck == "done" ? SetupStepState.Done : SetupStepState.Pending,
            lineCount > 0 ? $"{lineCount} service line(s) defined." : "None defined: profiles by service line and filtering by practice area are not available.",
            false, true, OnboardingSkill, ["list_service_lines", "upsert_service_line"]));

        steps.Add(new(Threshold, "KEEP threshold",
            Ack(Threshold) == "done" ? SetupStepState.Done : SetupStepState.Pending,
            $"Score >= {settings.Get(WorkspaceSettings.Threshold)} is kept" + (Ack(Threshold) == "done" ? "." : " (default, not confirmed yet)."),
            true, true, OnboardingSkill, ["update_settings"]));

        var purge = settings.GetBool(WorkspaceSettings.PurgeEnabled);
        steps.Add(new(Retention, "Retention policy for DELETE emails",
            Ack(Retention) == "done" ? SetupStepState.Done : SetupStepState.Pending,
            (purge ? "Purge allowed after confirmation" : "Cold tier: DELETE emails are kept, purge disabled") +
            (Ack(Retention) == "done" ? "." : " (default, not confirmed yet)."),
            true, true, OnboardingSkill, ["update_settings"]));

        var analysable = stats.ThreadsAnalyzed + stats.ThreadsPending;
        steps.Add(new(Analysis, "AI analysis of the threads",
            stats.Threads == 0 || stats.ThreadsPending > 0 ? SetupStepState.Pending : SetupStepState.Done,
            stats.Threads == 0 ? "Nothing to analyse yet."
            : $"{stats.ThreadsAnalyzed:N0}/{analysable:N0} threads analysed" +
              (stats.ThreadsNeedingUpdate > 0 ? $", {stats.ThreadsNeedingUpdate:N0} need an update" : ""),
            true, false, CurateSkill, ["claim_threads", "submit_analysis", "get_progress"]));

        var ip = new Knowledge.InsightService(repo).Progress();
        steps.Add(new(Insights, "Knowledge pass (insights) for profiles and precedents",
            ip.Eligible == 0 ? SetupStepState.Pending : ip.Pending == 0 ? SetupStepState.Done : SetupStepState.Pending,
            ip.Eligible == 0 ? "Runs on analysed threads that keep at least one email."
            : $"{ip.Done:N0}/{ip.Eligible:N0} threads have an insight",
            false, false, CurateSkill, ["claim_insights", "submit_insights"]));

        var sp = MailVault.Core.Semantic.SemanticService.Status(repo);
        steps.Add(new(Semantic, "Search by meaning (local model)",
            !sp.ModelReady ? SetupStepState.Pending : sp.Pending == 0 ? SetupStepState.Done : SetupStepState.Pending,
            !sp.ModelReady ? sp.Problem ?? "Model not ready."
                : $"{sp.Embedded:N0}/{sp.Eligible:N0} eligible threads have a meaning vector ({sp.Model}); {sp.Skipped:N0} of {sp.TotalThreads:N0} threads are skipped on purpose (every email DELETE or purged).",
            false, false, ResearchSkill, ["update_settings", "start_embed", "get_job"]));

        static bool Finished(SetupStep s) => s.State is SetupStepState.Done or SetupStepState.Skipped;
        var required = steps.Where(s => s.Required).ToList();
        var next = steps.FirstOrDefault(s => s.Required && !Finished(s)) ?? steps.FirstOrDefault(s => !Finished(s));
        var done = required.Count(Finished);
        return new SetupStatusReport(done, required.Count, done == required.Count, next, steps) { Queues = new SetupQueues(ip, ap, sp) };
    }

    /// <summary>Records the user's decision on an acknowledgeable step: done, skipped (optional steps only) or pending (undo).</summary>
    public static void Acknowledge(Repository repo, string step, string state)
    {
        var id = Acknowledgeable.FirstOrDefault(s => string.Equals(s, step?.Trim(), StringComparison.OrdinalIgnoreCase))
                 ?? throw new ArgumentException($"step must be one of: {string.Join(", ", Acknowledgeable)} (the other steps follow from the data).");
        var st = state?.Trim().ToLowerInvariant() switch
        {
            "done" => "done",
            "skipped" when id is Projects or ServiceLines => "skipped",
            "skipped" => throw new ArgumentException($"{id} is required and cannot be skipped."),
            "pending" => null,
            _ => throw new ArgumentException("state must be done, skipped or pending."),
        };
        repo.SetSetting(AckKey(id), st is null ? null : $"{st}|{DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)}");
        repo.RecordAudit("setup.step", "setup", id, st ?? "pending");
    }
}
