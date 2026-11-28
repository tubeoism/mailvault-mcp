using System.Globalization;
using Dapper;
using MailVault.Core.Analysis;
using MailVault.Core.Domain;
using MailVault.Core.Setup;

namespace MailVault.Core.Agent;

/// <param name="Id">Stable id: setup, analysis, retry_failed, insights, attachments, reindex, embed, semantic_setup, review, profiles, cleanup.</param>
/// <param name="Size">What is left, in words (e.g. "1,187 threads, 9,400 emails").</param>
/// <param name="EstimatedTokens">Rough AI input+output tokens for the whole task; 0 for local jobs that use no AI.</param>
/// <param name="Unattended">May run in an unattended (scheduled) run; tasks that decide or delete always need the user.</param>
public sealed record Recommendation(string Id, string Title, string Skill, IReadOnlyList<string> Tools, string Size, long EstimatedTokens,
    bool Unattended);

/// <summary>One unattended run as recorded by <see cref="WorkspaceOperations.RecordAutorun"/>.</summary>
public sealed class AutorunRun
{
    public long Id { get; set; }
    public DateTime StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }
    public string Channel { get; set; } = "";
    public string Tasks { get; set; } = "";
    public int ThreadsDone { get; set; }
    public int EmailsDone { get; set; }
    public int InsightsDone { get; set; }
    public double? WindowPercentBefore { get; set; }
    public double? WindowPercentAfter { get; set; }
    public string? StopReason { get; set; }
    public string? Note { get; set; }
}

/// <summary>Vault overview for a new or returning user (mailvault-start) and the bookkeeping of unattended runs.</summary>
public sealed partial class WorkspaceOperations
{
    /// <summary>
    /// Where the vault stands in one call: volumes, setup, every work queue (with a token estimate for AI work), ranked
    /// recommendations and the unattended-run settings with recent runs and their measured cost.
    /// </summary>
    public ToolResult Overview(JobInfo? running = null)
    {
        using var perfScope = Diagnostics.Perf.Measure("WorkspaceOperations.Overview");
        var stats = repo.GetStats();
        var setup = Setup.SetupStatus.Compute(repo, stats);
        var analysis = new AnalysisService(repo);
        var groups = new[] { ThreadGroup.Client, ThreadGroup.Project, ThreadGroup.Internal }
            .Select(g => (Group: g, Est: analysis.Estimate(g)))
            .Select(x => new
            {
                Group = x.Group.ToString().ToUpperInvariant(), x.Est.Threads, x.Est.Emails,
                EstimatedTokens = x.Est.InputTokens + x.Est.OutputTokens,
            }).ToList();
        var insights = Insights.Progress();
        var attachments = Attachments.Progress();
        var semantic = Semantic.SemanticService.Status(repo);
        var searchComplete = SearchIndex.IndexComplete;
        var profiles = Profiles.Candidates();
        var openHolds = Holds.List(includeReleased: false).Count;
        var autorun = AutorunSettings.Load(repo);
        var runs = AutorunRuns(10);

        var recs = new List<Recommendation>();
        string N(long n) => n.ToString("N0", CultureInfo.InvariantCulture);
        if (!setup.Complete && setup.Next is { } next)
            recs.Add(new("setup", $"Finish setup: {next.Title}", next.Skill, next.Tools, $"{setup.Done}/{setup.Total} required steps done", 0, false));
        var pendingThreads = groups.Sum(g => g.Threads);
        if (pendingThreads > 0)
            recs.Add(new("analysis", "Score and summarise the threads waiting for AI analysis", Setup.SetupStatus.CurateSkill,
                ["claim_threads", "submit_analysis", "release_threads"],
                $"{N(pendingThreads)} threads, {N(groups.Sum(g => g.Emails))} emails ({string.Join(", ", groups.Where(g => g.Threads > 0).Select(g => $"{g.Group} {N(g.Threads)}"))})",
                groups.Sum(g => g.EstimatedTokens), true));
        if (stats.ThreadsFailed > 0)
            recs.Add(new("retry_failed", "Put the threads whose analysis failed back in the queue", Setup.SetupStatus.CurateSkill, ["retry_failed"],
                $"{N(stats.ThreadsFailed)} threads", 0, false));
        if (insights.Pending > 0)
            recs.Add(new("insights", "Knowledge pass (issue, approach, outcome, cited facts) for profiles and precedents", Setup.SetupStatus.CurateSkill,
                ["claim_insights", "submit_insights", "release_insights"], $"{N(insights.Pending)} threads",
                // ~ the scoring cost of the same threads, but only the threads that keep something.
                insights.Pending * 6_000L, true));
        if (attachments.Pending > 0)
            recs.Add(new("attachments", "Read the text inside attachments (local job, no AI)", Setup.SetupStatus.ResearchSkill,
                ["start_extract_attachments", "get_job"], $"{N(attachments.Pending)} emails with attachments", 0, true));
        if (!searchComplete)
            recs.Add(new("reindex", "Build the full-text search index (local job, no AI)", Setup.SetupStatus.ResearchSkill, ["start_reindex", "get_job"],
                "older emails are not searchable yet", 0, true));
        if (semantic.ModelReady && semantic.Pending > 0)
            recs.Add(new("embed", "Compute meaning vectors for search by meaning (local job, no AI)", Setup.SetupStatus.ResearchSkill,
                ["start_embed", "get_job"], $"{N(semantic.Pending)} threads", 0, true));
        else if (!semantic.ModelReady)
            recs.Add(new("semantic_setup", "Optional: set up a local embedding model for search by meaning", Setup.SetupStatus.ResearchSkill,
                ["update_settings"], semantic.Problem ?? "not configured", 0, false));
        if (stats.ThreadsAnalyzed > 0)
            recs.Add(new("review", "Review a sample of KEEP/DELETE decisions and misclassified threads", Setup.SetupStatus.CurateSkill,
                ["search_threads", "get_thread", "set_disposition", "set_thread_classification"],
                $"{N(stats.Keep)} KEEP / {N(stats.Delete)} DELETE emails", 0, false));
        var profileWork = profiles.Count(p => p.Status != MailVault.Core.Knowledge.ProfileStatus.Current && p.WithInsight > 0);
        if (profileWork > 0)
            recs.Add(new("profiles", "Write or refresh client / project profiles", Setup.SetupStatus.ProfileSkill,
                ["list_profiles", "claim_profile", "submit_profile"], $"{N(profileWork)} profiles missing or out of date", 0, false));
        if (stats.Delete > 0 && pendingThreads == 0)
            recs.Add(new("cleanup", "Free space: purge the workspace copies of DELETE emails (asks twice)", "mailvault-cleanup",
                ["purge_deleted"], $"{N(stats.Delete)} DELETE emails", 0, false));

        var warnings = setup.Steps.Where(s => s.State == SetupStepState.Attention).Select(s => $"{s.Title}: {s.Detail}").ToList();
        if (openHolds > 0) warnings.Add($"{openHolds} legal hold(s) open: held emails are never purged.");
        var nextSteps = new List<string>();
        if (recs.FirstOrDefault() is { } first)
            nextSteps.Add($"Suggest '{first.Id}' first ({first.Skill}). Unattended-capable tasks: {string.Join(", ", recs.Where(r => r.Unattended).Select(r => r.Id).DefaultIfEmpty("none"))}.");
        if (!autorun.Enabled && recs.Any(r => r.Unattended))
            nextSteps.Add("Unattended runs are off: offer the mailvault-start schedule (it needs update_settings autorun.enabled=true, two-phase).");

        return new ToolResult(new
        {
            Vault = new
            {
                stats.Emails, stats.Threads, stats.Sources, stats.SourcesDone, stats.Duplicates, IngestErrors = stats.Errors,
                Groups = new { stats.Client, stats.Project, stats.Internal },
                Dispositions = new { stats.Keep, stats.Delete },
            },
            Setup = new { setup.Done, setup.Total, setup.Complete, Next = setup.Next?.Id,
                Open = setup.Steps.Where(s => s.State is SetupStepState.Pending or SetupStepState.Attention).Select(s => s.Id) },
            Queues = new
            {
                Analysis = new { Pending = stats.ThreadsPending, NeedsUpdate = stats.ThreadsNeedingUpdate, Failed = stats.ThreadsFailed,
                    Analysed = stats.ThreadsAnalyzed, ByGroup = groups },
                Insights = insights,
                Attachments = new { attachments.EmailsWithAttachments, attachments.Scanned, attachments.Pending, attachments.Failed },
                Semantic = new { semantic.ModelReady, semantic.Model, semantic.Eligible, semantic.Embedded, semantic.Pending },
                SearchIndexComplete = searchComplete,
                Profiles = new
                {
                    Missing = profiles.Count(p => p.Status == MailVault.Core.Knowledge.ProfileStatus.Missing),
                    Stale = profiles.Count(p => p.Status == MailVault.Core.Knowledge.ProfileStatus.Stale),
                    Current = profiles.Count(p => p.Status == MailVault.Core.Knowledge.ProfileStatus.Current),
                },
                OpenHolds = openHolds,
            },
            RunningJob = running is null ? null : new { running.Id, running.Kind, running.Done, running.Total },
            Recommendations = recs,
            Autorun = new
            {
                Settings = autorun,
                RecentRuns = runs,
                Cost = AutorunCost(runs),
            },
        }, warnings, nextSteps);
    }

    /// <summary>Latest unattended runs, newest first.</summary>
    public IReadOnlyList<AutorunRun> AutorunRuns(int limit = 20)
    {
        using var c = repo.Db.Open();
        return c.Query<AutorunRun>("""
            SELECT id, started_utc AS StartedUtc, finished_utc AS FinishedUtc, channel, tasks, threads_done AS ThreadsDone,
                   emails_done AS EmailsDone, insights_done AS InsightsDone, window_percent_before AS WindowPercentBefore,
                   window_percent_after AS WindowPercentAfter, stop_reason AS StopReason, note
            FROM autorun_runs ORDER BY started_utc DESC, id DESC LIMIT @limit
            """, new { limit = Math.Clamp(limit, 1, 200) }).ToList();
    }

    /// <summary>
    /// Measured cost of past runs: how many percent of the usage window 100 analysed threads took (runs that finished inside
    /// one window and moved it). Null until such a run exists.
    /// </summary>
    public static object? AutorunCost(IReadOnlyList<AutorunRun> runs)
    {
        var usable = runs.Where(r => r.FinishedUtc is not null && r.WindowPercentBefore is { } b && r.WindowPercentAfter is { } a
                                     && a > b && r.ThreadsDone + r.InsightsDone > 0).ToList();
        if (usable.Count == 0) return null;
        var percent = usable.Sum(r => r.WindowPercentAfter!.Value - r.WindowPercentBefore!.Value);
        var work = usable.Sum(r => r.ThreadsDone + r.InsightsDone);
        return new { Runs = usable.Count, WindowPercentPer100Threads = Math.Round(percent * 100 / work, 1) };
    }

    /// <summary>
    /// Bookkeeping and the go/no-go of an unattended run. action=start opens a run (returns its id) and decides whether it may
    /// work; check decides again mid-run with fresh usage; finish closes the run with what it did and why it stopped.
    /// The usage numbers are the AI tool's own (the app cannot see them); unknown values may be omitted.
    /// </summary>
    public ToolResult RecordAutorun(string action, long? runId, AutorunUsage? usage, string? usageJson, string? tasks,
        int threadsDone, int emailsDone, int insightsDone, string? stopReason, string? note, DateTime? nowUtc = null)
    {
        var now = nowUtc ?? DateTime.UtcNow;
        var decision = AutorunPolicy.Decide(AutorunSettings.Load(repo), usage, now);
        string Trim(string? s, int max) => (s ?? "").Trim() is { Length: > 0 } t ? Text.TextNormalizer.Truncate(t, max) : "";
        switch (action?.Trim().ToLowerInvariant())
        {
            case "start":
            {
                using var c = repo.Db.Open();
                var id = c.ExecuteScalar<long>("""
                    INSERT INTO autorun_runs(started_utc, channel, tasks, usage_before, window_percent_before, stop_reason, finished_utc, note)
                    VALUES (@now, @channel, @tasks, @usage, @w, @stop, @finished, @note) RETURNING id
                    """, new
                {
                    now, channel = Channel(), tasks = Trim(tasks, 200) is { Length: > 0 } t ? t : string.Join(",", decision.Tasks),
                    usage = Trim(usageJson, 2000), w = usage?.WindowPercent,
                    stop = decision.Proceed ? null : "budget_or_disabled", finished = decision.Proceed ? (DateTime?)null : now,
                    note = decision.Proceed ? Trim(note, 500) : decision.Reason,
                });
                repo.RecordAudit("autorun.start", "autorun", id.ToString(CultureInfo.InvariantCulture), decision.Proceed ? "proceed" : decision.Reason);
                return new ToolResult(new { RunId = id, decision.Proceed, decision.Reason, Limits = decision, Deadline = now.AddMinutes(decision.MaxMinutes) },
                    null, [decision.Proceed
                        ? $"Work on {string.Join(", ", decision.Tasks)} in this order; call record_autorun action=check with fresh usage after each batch; stop at {decision.StopAtWindowPercent}% of the window, {decision.StopAtWeeklyPercent}% of the week or after {decision.MaxMinutes} minutes, release leases, then action=finish."
                        : "Do not work now. The run is already closed; report the reason in one line."]);
            }
            case "check":
                return new ToolResult(new { decision.Proceed, decision.Reason, Limits = decision });
            case "finish":
            {
                if (runId is not { } id) throw new ArgumentException("finish needs the run_id returned by start.");
                using var c = repo.Db.Open();
                var n = c.Execute("""
                    UPDATE autorun_runs SET finished_utc=@now, usage_after=@usage, window_percent_after=@w, threads_done=@threadsDone,
                           emails_done=@emailsDone, insights_done=@insightsDone, stop_reason=@stop, note=COALESCE(NULLIF(@note,''), note)
                    WHERE id=@id AND finished_utc IS NULL
                    """, new
                {
                    id, now, usage = Trim(usageJson, 2000), w = usage?.WindowPercent, threadsDone = Math.Max(0, threadsDone),
                    emailsDone = Math.Max(0, emailsDone), insightsDone = Math.Max(0, insightsDone),
                    stop = Trim(stopReason, 60) is { Length: > 0 } s ? s : "done", note = Trim(note, 500),
                });
                if (n == 0) throw new ArgumentException($"Run {id} does not exist or is already finished.");
                repo.RecordAudit("autorun.finish", "autorun", id.ToString(CultureInfo.InvariantCulture),
                    $"{threadsDone} threads, {insightsDone} insights; {stopReason}");
                return new ToolResult(new { RunId = id, Cost = AutorunCost(AutorunRuns(20)) });
            }
            default:
                throw new ArgumentException("action must be start, check or finish.");
        }
    }
}
