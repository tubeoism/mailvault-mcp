using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using MailVault.Core;
using MailVault.Core.Agent;
using MailVault.Core.Analysis;
using MailVault.Core.Ingestion;
using MailVault.Core.Knowledge;

/// <summary>Services shared by the MCP tools of one server process.</summary>
internal sealed record McpContext(AgentBridge Bridge, WorkspaceOperations Ops, JobManager Jobs, IMailSourceFactory Sources, string? SourceFolder)
{
    /// <summary>Lease owner of claimed threads: "mcp:&lt;channel&gt;".</summary>
    public string Owner => "mcp:" + Bridge.Channel;

    /// <summary>Compact JSON (tokens matter to the agent), enums as names, nulls omitted.</summary>
    public static readonly JsonSerializerOptions Json = new(AgentBridge.Json)
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string Out(object? value) => JsonSerializer.Serialize(value, Json);

    /// <summary>
    /// Runs a tool body; invalid input or a busy workspace becomes a tool error the agent can read. Every call is timed
    /// (<c>mcp.&lt;tool&gt;</c> in the perf log when slow). With <paramref name="ct"/> (look-ups only) the SQLite work stops when
    /// the client cancels or gives up, instead of running on and competing with the next call.
    /// </summary>
    public static string Run(Func<object?> body, CancellationToken ct = default, [System.Runtime.CompilerServices.CallerMemberName] string tool = "") =>
        RunText(() => Out(body()), ct, tool);

    /// <summary>Like <see cref="Run"/> for a tool that returns its own text.</summary>
    public static string RunText(Func<string> body, CancellationToken ct = default, [System.Runtime.CompilerServices.CallerMemberName] string tool = "")
    {
        using var perfScope = MailVault.Core.Diagnostics.Perf.Measure("mcp." + tool);
        using var cancel = MailVault.Core.Data.SqliteCancel.Scope(ct);
        try
        {
            // Never touch a database whose upgrade is still running in the background ("retry later" instead).
            Upgrade.EnsureReady(UpgradeWait, ct);
            return body();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            throw new McpException(ex.Message);
        }
        catch (Exception ex) when (ct.IsCancellationRequested && (MailVault.Core.Data.SqliteCancel.IsInterrupted(ex) || ex is OperationCanceledException))
        {
            throw new McpException("Cancelled.");
        }
    }

    /// <summary>Background upgrade of the workspace database started by the server (Program.cs); tools wait for it.</summary>
    public static MailVault.Core.Data.WorkspaceUpgrade Upgrade { get; set; } = MailVault.Core.Data.WorkspaceUpgrade.Completed;

    /// <summary>How long one tool call waits for a running upgrade before it answers "upgrading, retry later".</summary>
    public static readonly TimeSpan UpgradeWait = TimeSpan.FromSeconds(15);

    public const string ServerInstructions =
        "Mail Vault — the user's Outlook email archive as a local, private workspace (PST → deduplicated store → threads → " +
        "classification → AI scoring → review → export). START every session or large task with get_setup_status and follow its " +
        "Next/NextSteps. Guided skills (MCP prompts of the same name; full text via get_guide or resource mailvault://guide/<name>): " +
        "mailvault-start (new or returning user who does not know what to do: get_overview dashboard, suggested tasks, and a schedule " +
        "that scores mail unattended when the AI tool has spare usage, via record_autorun) and " +
        "mailvault-onboarding (first-time setup: firm, internal domains, scan, tagging, projects, threshold, retention) and " +
        "mailvault-curate (AI scoring with claim_threads/submit_analysis, review, fixing misclassified threads) and mailvault-research " +
        "(answer professional questions from past correspondence with search/get_thread/get_email, citing E<id>/T<id>), mailvault-evidence " +
        "(legal hold and verifiable evidence packs for a dispute), mailvault-profile (profile of a client, project or service line from " +
        "the insight pass: claim_insights/submit_insights, claim_profile/submit_profile) and mailvault-cleanup (controlled purge of DELETE " +
        "emails). For 'how did we handle X before' questions use find_precedents, then read the threads. claim_threads / claim_insights " +
        "batches fit maxChars (default 50000); pass instructions=false after the first claim. Agree the scope first " +
        "(get_progress with client/project/group gives its size and token estimate), then claim with the same client/project/group filter. " +
        "submit_analysis answers PARTIAL when emails were skipped (they return to the queue) and ERROR for an EmailId outside the thread " +
        "(nothing saved: fix and resubmit); release_threads makes a thread wait before it is offered again. Emails an 'always delete' " +
        "retention rule matches are never sent for scoring — propose such rules for automatic notifications. When scoring with " +
        "subagents, run at most 3 at once (SQLite has one writer) and give each an explicit scope (claim/submit/release until the " +
        "queue or a time box ends). Wait for jobs with get_job waitSeconds=45 (repeat while Running), never with sleep commands. Ask the user at most " +
        "1-3 questions per turn and offer a recommended default. Group model: CLIENT/<client>/<recurring project | Chung>, " +
        "PROJECT/<one-off engagement (KH: client)> or internal project, INTERNAL/<topic>. KEEP/DELETE per email = manual choice, else a retention rule (list_retention_rules / set_retention_rule; KEEP wins), else the AI score vs the threshold. Long operations return a job id: get_job with waitSeconds. " +
        "Safety: " + MailVault.Core.Text.UntrustedText.Notice + " update_settings is two-phase (first call previews and returns confirmToken; apply only after the user approves). " +
        "Before changing many rules, tagging in bulk, classifying threads by hand or purging, show the user what you intend and wait " +
        "for confirmation. purge_deleted, tag_participants, set_retention_rule, set_threshold, release_hold, remove_from_hold and set_disposition above 20 emails are two-phase like update_settings: never pass the purge confirmToken unless the user explicitly approved that purge; never release a hold unless the user says the matter is closed. Source .pst files " +
        "are read-only and never modified.";

    public const string ReadOnlyNote =
        " This server runs READ-ONLY: only look-up tools are available; tell the user to use the full configuration to change anything.";
}

[McpServerToolType]
internal sealed class MailVaultTools(McpContext ctx)
{
    private AgentBridge Bridge => ctx.Bridge;
    private WorkspaceOperations Ops => ctx.Ops;

    // ------------------------------------------------------------------ overview & look-ups
    [McpServerTool(Name = "get_progress", ReadOnly = true),
     Description("Counts of emails/threads, groups, analysis progress, KEEP/DELETE, emails decided by retention rules without the AI, and the running job. With group/client/project: also the scoring queue of that scope (claimable, deferred, leased threads) and its estimated size in emails and tokens — use it to agree a scope with the user before claiming.")]
    public string GetProgress(
        [Description("Scope: CLIENT, PROJECT or INTERNAL.")] string? group = null,
        [Description("Scope: client name contains.")] string? client = null,
        [Description("Scope: project name contains.")] string? project = null, CancellationToken ct = default)
        => McpContext.Run(() =>
        {
            var filter = new ClaimFilter(AgentBridge.ParseGroup(group), client, project);
            return new { Progress = Bridge.Progress(), Scope = filter.IsEmpty ? null : Bridge.Scope(filter), Running = ctx.Jobs.Running, Agent = Bridge.Channel };
        }, ct);

    [McpServerTool(Name = "list_sources", ReadOnly = true), Description("Every scanned .pst: status (pending/running/done/partial/failed), item counts, duplicates, errors and the last error.")]
    public string ListSources() => McpContext.Run(() => Ops.ListSources());

    [McpServerTool(Name = "list_ingest_issues", ReadOnly = true),
     Description("Items a scan could not read yet — why get_setup_status shows the scan step as needing attention: source file, Outlook folder, item key, kind (folder = whole folder unreadable, message = one item, eml = read but the .eml could not be written), error, attempts. The next start_scan retries them; close Outlook first if files are locked.")]
    public string ListIngestIssues([Description("Page size (1-200).")] int limit = 50, [Description("Rows to skip.")] int offset = 0)
        => McpContext.Run(() => Ops.ListIngestIssues(limit, offset));

    [McpServerTool(Name = "search_threads", ReadOnly = true),
     Description("List/filter conversation threads by classification, status, client, project, period or participant domain (text = simple contains on subject/summary). For finding content by words use `search` instead. Returns total + a page of threads with group, client, project, AI status and KEEP/DELETE counts.")]
    public string SearchThreads(
        [Description("Text in subject, client, project, topic or AI summary.")] string? text = null,
        [Description("CLIENT, PROJECT, INTERNAL or UNCLASSIFIED.")] string? group = null,
        [Description("AI status: PENDING, LEASED, DONE or NEEDS_UPDATE.")] string? status = null,
        [Description("Client name contains.")] string? client = null,
        [Description("Project name contains.")] string? project = null,
        [Description("Threads active on/after this date (yyyy-MM-dd).")] string? from = null,
        [Description("Threads started on/before this date (yyyy-MM-dd).")] string? to = null,
        [Description("A participant's domain or address contains this (e.g. delta.vn).")] string? domain = null,
        [Description("true = only manually classified threads, false = only rule-classified.")] bool? manual = null,
        [Description("Page size (1-200).")] int limit = 50,
        [Description("Rows to skip.")] int offset = 0,
        [Description("KEEP = has a KEEP email, DELETE = has a DELETE email, ALL_DELETE = every decided email is DELETE (final decision: manual > rule > AI).")] string? disposition = null,
        [Description("true = a random sample instead of newest first (spot-check DELETE decisions before a purge).")] bool sample = false,
        CancellationToken ct = default)
        => McpContext.Run(() => Ops.SearchThreads(text, group, status, client, project, from, to, domain, manual, limit, offset, disposition, sample), ct);

    [McpServerTool(Name = "get_thread", ReadOnly = true),
     Description("One thread: classification, participants, AI summary and its emails in order (quote-stripped body truncated to maxChars, score, KEEP/DELETE, rationale). Page long threads with emailOffset.")]
    public string GetThread(
        [Description("Thread id.")] long threadId,
        [Description("First email to return (0-based).")] int emailOffset = 0,
        [Description("Emails to return (1-100).")] int emailLimit = 30,
        [Description("Max characters of body per email (200-50000).")] int maxChars = 3000, CancellationToken ct = default)
        => McpContext.Run(() => Ops.GetThread(threadId, emailOffset, emailLimit, maxChars), ct);

    [McpServerTool(Name = "search_emails", ReadOnly = true), Description("List individual emails by sender, participant domain and date range (text = simple contains on subject/body, newest first). For ranked full-text search use `search`. Returns email and thread ids with a snippet.")]
    public string SearchEmails(string? text = null, string? sender = null, string? domain = null,
        [Description("yyyy-MM-dd")] string? from = null, [Description("yyyy-MM-dd")] string? to = null, int limit = 50, int offset = 0,
        [Description("A recipient (To/Cc/Bcc) name, address or domain contains this.")] string? recipient = null, CancellationToken ct = default)
        => McpContext.Run(() => Ops.SearchEmails(text, sender, domain, from, to, limit, offset, recipient), ct);

    [McpServerTool(Name = "get_audit_log", ReadOnly = true), Description("Latest recorded changes: manual KEEP/DELETE, purges, rule changes, manual classifications, threshold changes.")]
    public string GetAuditLog([Description("Entries (1-1000).")] int limit = 100) => McpContext.Run(() => Ops.AuditLog(limit));

    // ------------------------------------------------------------------ rules & tagging
    [McpServerTool(Name = "get_rules", ReadOnly = true), Description("All classification rules: internal domains, clients, neutral parties, projects (kind, client, keywords, period, parties) and internal topics.")]
    public string GetRules() => McpContext.Run(() => Ops.GetRules());

    [McpServerTool(Name = "list_domains", ReadOnly = true),
     Description("External domains (and individual addresses at public mail providers) seen in the emails, with email/thread counts, contact names, sample subjects, a suggested client code and the current tag.")]
    public string ListDomains(
        [Description("Minimum emails per domain.")] int minEmails = 2,
        [Description("Only this current tag: NONE (untagged), CLIENT, INTERNAL, NEUTRAL or PROJECT_PARTY.")] string? tag = null,
        [Description("Text in domain, contact names or subjects.")] string? search = null,
        [Description("Max rows (1-1000).")] int limit = 100, CancellationToken ct = default)
        => McpContext.Run(() => Ops.ListDomains(minEmails, tag, search, limit), ct);

    [McpServerTool(Name = "tag_participants", Idempotent = true),
     Description("Tag domains/addresses in one batch. tag: CLIENT (client_name required), INTERNAL, NEUTRAL (auditors, vendors, notifications), PROJECT_PARTY (party of one project only: project + role client|target|advisor|counterparty|other; client_name = party name) or NONE (remove). Two-phase: without confirmToken it previews each key's current tag → new tag and returns confirmToken; show it to the user and call again with the same items and the token only after approval. Then run start_reclassify.")]
    public string TagParticipants([Description("Items to tag.")] TagItem[] items,
        [Description("Token from the preview call; omit to preview.")] string? confirmToken = null)
        => McpContext.Run(() => Ops.TagParticipants(items, confirmToken));

    [McpServerTool(Name = "list_projects", ReadOnly = true), Description("Projects with kind (recurring/oneoff/internal), client, keywords, period, parties and how many threads/emails they currently hold.")]
    public string ListProjects() => McpContext.Run(() => Ops.ListProjects());

    [McpServerTool(Name = "upsert_project", Idempotent = true),
     Description("Create or update a project by name. kind: recurring (a regular client's engagement → CLIENT/<client>/<project>; client required), oneoff (M&A, due diligence… → PROJECT/<project> (KH: client), wins over client tags) or internal (all-internal threads). keywords: comma-separated (or a regex with isRegex) matched in subjects/bodies; may be empty if parties identify it. start/end: yyyy-MM-dd (empty string clears). Omitted fields are unchanged.")]
    public string UpsertProject(string name, string? kind = null, string? client = null, string? keywords = null, bool? isRegex = null,
        string? start = null, string? end = null, string? note = null)
        => McpContext.Run(() => Ops.UpsertProject(new ProjectInput(name, kind, client, keywords, isRegex, start, end, note)));

    [McpServerTool(Name = "remove_project", Destructive = true), Description("Delete a project rule and its parties (threads move at the next reclassification).")]
    public string RemoveProject(string name) => McpContext.Run(() => new { Removed = Ops.RemoveProject(name) });

    [McpServerTool(Name = "set_project_parties", Idempotent = true),
     Description("Add/replace or remove parties of a project: domain or address with role client|target|advisor|counterparty|other and a display name. Parties count only for that project and only within its period (−30/+90 days).")]
    public string SetProjectParties(string project, [Description("Parties to add or update.")] PartyInput[]? add = null,
        [Description("Domains/addresses to remove.")] string[]? remove = null)
        => McpContext.Run(() => Ops.SetProjectParties(project, add, remove));

    [McpServerTool(Name = "suggest_projects", ReadOnly = true),
     Description("Candidate one-off engagements: untagged external domains grouped into bursts of activity, with code names found in subjects ('Project X', 'DD …', 'M&A …'), sample subjects/thread ids and the other external parties involved. Use it to propose upsert_project + set_project_parties.")]
    public string SuggestProjects([Description("Minimum threads per burst.")] int minThreads = 3,
        [Description("Days without activity that end a burst.")] int gapDays = 90, int limit = 20)
        => McpContext.Run(() => Ops.SuggestProjects(minThreads, gapDays, limit));

    [McpServerTool(Name = "set_internal_topic", Idempotent = true), Description("Create or update an internal topic: keywords (subject/body) and folderKeywords (Outlook folder path), comma-separated.")]
    public string SetInternalTopic(string topic, string? keywords = null, string? folderKeywords = null)
        => McpContext.Run(() => Ops.SetInternalTopic(topic, keywords, folderKeywords));

    [McpServerTool(Name = "remove_internal_topic", Destructive = true), Description("Delete an internal topic rule.")]
    public string RemoveInternalTopic(string topic) => McpContext.Run(() => new { Removed = Ops.RemoveInternalTopic(topic) });

    [McpServerTool(Name = "preview_classification", ReadOnly = true), Description("Current vs proposed classification of up to 200 threads with the current rules (nothing is written).")]
    public string PreviewClassification(long[] threadIds) => McpContext.Run(() => Ops.PreviewClassification(threadIds));

    [McpServerTool(Name = "set_thread_classification", Idempotent = true),
     Description("Classify threads by hand (kept on every reclassification until cleared). group CLIENT needs client (project optional = sub-folder); PROJECT needs project (kind taken from the project rule; client optional); INTERNAL takes an optional topic. Add a short note explaining why.")]
    public string SetThreadClassification(long[] threadIds, string group, string? client = null, string? project = null, string? topic = null, string? note = null)
        => McpContext.Run(() => Ops.SetThreadClassification(threadIds, group, client, project, topic, note));

    [McpServerTool(Name = "clear_thread_classification", Idempotent = true), Description("Remove manual classifications; the rules apply again at once.")]
    public string ClearThreadClassification(long[] threadIds) => McpContext.Run(() => Ops.ClearThreadClassification(threadIds));

    // ------------------------------------------------------------------ AI analysis
    [McpServerTool(Name = "claim_threads"),
     Description("Lease up to `count` (1-20) threads to analyse for 30 minutes, as plain text: the scoring rubric (INSTRUCTIONS) and, per thread, a THREAD block with the EmailIds that must each be assessed (only the new emails for an INCREMENTAL UPDATE, at most 150 per part of a long thread) and its prompt. Filter by group, client, project (contains) or thread ids to stay within the user's scope. The batch fits in `maxChars` (default 50000): fewer threads come back when they are long, and a single long thread is cut to fit (marked TRUNCATED). Emails decided by an 'always delete' retention rule are never sent. Pass instructions=false after the first claim of a session to save tokens.")]
    public string ClaimThreads(
        [Description("Number of threads to claim (1-20).")] int count = 3,
        [Description("Optional group filter: CLIENT, PROJECT or INTERNAL.")] string? group = null,
        [Description("Size limit of the whole result in characters (10000-8000000, default 50000).")] int? maxChars = null,
        [Description("Include the scoring rubric (default true; false when you already have it from an earlier claim).")] bool instructions = true,
        [Description("Only threads whose client name contains this.")] string? client = null,
        [Description("Only threads whose project name contains this.")] string? project = null,
        [Description("Only these thread ids.")] long[]? threadIds = null)
        => McpContext.RunText(() => AgentBridge.FormatText(Bridge.ClaimIn(count,
            new ClaimFilter(AgentBridge.ParseGroup(group), client, project, threadIds), ctx.Owner, maxChars, instructions)));

    [McpServerTool(Name = "submit_analysis"),
     Description("Save the analysis of one claimed thread. Disposition is recomputed from RetentionScore and the configured threshold. An EmailId that is not in the thread is an error (nothing saved, the lease stays: fix and resubmit). Skipped EmailIds get no score: the reply starts with PARTIAL and the thread returns to the queue asking only for them.")]
    public string SubmitAnalysis(
        [Description("ThreadId from claim_threads.")] long threadId,
        [Description("Analysis with ProblemContext, ProfessionalExchange (list of bullet strings) and EmailAssessments (EmailId, RetentionScore 1-5, Disposition KEEP/DELETE, Rationale).")] ThreadAnalysis analysis)
        => McpContext.RunText(() => Bridge.Submit(threadId, analysis, ctx.Owner));

    [McpServerTool(Name = "release_threads"),
     Description("Return claimed threads you could not analyse to the queue. They wait (2 h, longer after each release) before being offered ahead of other threads, so the next claim does not hand the same thread back.")]
    public string ReleaseThreads([Description("Thread ids to release.")] long[] threadIds,
        [Description("Why: too_long, error or out_of_scope (reported only).")] string? reason = null)
        => McpContext.RunText(() => Bridge.Release(threadIds, reason));

    [McpServerTool(Name = "record_autorun"),
     Description("Unattended (scheduled) runs: go/no-go and bookkeeping. action=start opens a run and returns RunId, Proceed, Reason and the limits (tasks in order, stop at window/weekly percent, minutes, agents) from the autorun.* settings and the usage you pass; Proceed=false means stop now (the run is closed). action=check decides again mid-run with fresh usage (call it after each batch). action=finish closes the run with what was done and why it stopped (done, budget, time, queue_empty, error). Usage = the AI tool's plan usage as you read it (e.g. get_usage in Claude Code): percent of the current window (5-hour limit), percent of the week, weekly reset time; omit what you do not know.")]
    public string RecordAutorun(
        [Description("start, check or finish.")] string action,
        [Description("finish: the RunId returned by start.")] long? runId = null,
        [Description("Percent used of the current usage window (e.g. 5-hour limit), 0-100.")] double? windowPercent = null,
        [Description("Percent used of the weekly limit, 0-100.")] double? weeklyPercent = null,
        [Description("When the weekly limit resets (ISO 8601 with offset).")] string? weeklyResetsAt = null,
        [Description("When the current window resets (ISO 8601 with offset).")] string? windowResetsAt = null,
        [Description("start: tasks this run will do, comma-separated (default: autorun.tasks).")] string? tasks = null,
        [Description("finish: threads scored in this run.")] int threadsDone = 0,
        [Description("finish: emails scored in this run.")] int emailsDone = 0,
        [Description("finish: insights submitted in this run.")] int insightsDone = 0,
        [Description("finish: done, budget, time, queue_empty or error.")] string? stopReason = null,
        [Description("One short line for the run log (no email content).")] string? note = null)
        => McpContext.Run(() =>
        {
            static DateTime? When(string? s) => DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var d) ? d.UtcDateTime : null;
            var usage = windowPercent is null && weeklyPercent is null && weeklyResetsAt is null ? null
                : new AutorunUsage(windowPercent, weeklyPercent, When(weeklyResetsAt), When(windowResetsAt));
            var usageJson = usage is null ? null : JsonSerializer.Serialize(new { windowPercent, weeklyPercent, weeklyResetsAt, windowResetsAt });
            return Ops.RecordAutorun(action, runId, usage, usageJson, tasks, threadsDone, emailsDone, insightsDone, stopReason, note);
        });

    [McpServerTool(Name = "reanalyze_threads"), Description("Analyse whole threads again (e.g. after a rubric change): the summary is dropped and every email is sent at the next claim. Manual KEEP/DELETE decisions are kept.")]
    public string ReanalyzeThreads(long[] threadIds) => McpContext.Run(() => Ops.ReanalyzeThreads(threadIds));

    [McpServerTool(Name = "list_retention_rules", ReadOnly = true),
     Description("Retention rules (always KEEP / always DELETE by group, client, project, sender, subject or attachment), the KEEP threshold and the scoring criteria the AI uses (meaning of each score, extra criteria, prompt version). Decision order: manual > rule > AI score.")]
    public string ListRetentionRules() => McpContext.Run(() => Ops.ListRetentionRules());

    [McpServerTool(Name = "set_retention_rule"),
     Description("Add a rule the app applies without the AI: action KEEP or DELETE; kind group (value CLIENT|PROJECT|INTERNAL), client (client name), project (project name), sender (address or domain, sub-domains included), subject (words, accents ignored) or attachment (value = extensions like 'pdf, docx', empty = any attachment). Re-applied to every scored email; manual decisions still win; KEEP wins over DELETE. Show the user the rule and wait for approval first. Two-phase: without confirmToken it previews how many assessed emails the rule matches and how many decisions change, and returns confirmToken; call again with the same arguments and the token only after the user approved.")]
    public string SetRetentionRule(string action, string kind, string? value = null, string? note = null,
        [Description("Token from the preview call; omit to preview (how many assessed emails it matches and changes).")] string? confirmToken = null)
        => McpContext.Run(() => Ops.SetRetentionRule(action, kind, value, note, confirmToken));

    [McpServerTool(Name = "remove_retention_rule", Destructive = true), Description("Delete a retention rule by id; the emails it decided fall back to the AI score (manual decisions untouched).")]
    public string RemoveRetentionRule(long id) => McpContext.Run(() => Ops.RemoveRetentionRule(id));

    [McpServerTool(Name = "set_threshold", Idempotent = true), Description("KEEP threshold 1-5 (score >= threshold → KEEP); recomputes every AI disposition, manual decisions and rules untouched. Two-phase: without confirmToken it previews how many decisions flip each way and returns confirmToken; call again with the same threshold and the token only after the user approved.")]
    public string SetThreshold(int threshold, [Description("Token from the preview call; omit to preview.")] string? confirmToken = null)
        => McpContext.Run(() => Ops.SetThreshold(threshold, confirmToken));

    // ------------------------------------------------------------------ review
    [McpServerTool(Name = "set_disposition", Idempotent = true),
     Description("Manual decision on emails and/or every analysed email of threads: KEEP, DELETE, or AI (remove the manual decision). Give a short reason (audited). More than 20 emails (threads expanded): two-phase, the first call previews and returns confirmToken; call again with the same arguments and the token only after the user approved.")]
    public string SetDisposition(string disposition, long[]? emailIds = null, long[]? threadIds = null, string? reason = null,
        [Description("Token from the preview call; only needed above 20 emails.")] string? confirmToken = null)
        => McpContext.Run(() => Ops.SetDisposition(emailIds, threadIds, disposition, reason, confirmToken));

    // ------------------------------------------------------------------ jobs
    [McpServerTool(Name = "start_scan"),
     Description("Background job: read .pst, .ost and .mbox files (read-only) into the workspace store, then rebuild threads and classify. Default: the workspace source list (folders searched with sub-folders, single files; unticked entries skipped), set in the desktop app (Import data). Only new mail is read on a rescan. Returns a job id for get_job.")]
    public string StartScan([Description("Specific .pst/.ost files or folders, searched with sub-folders (default: the source list).")] string[]? paths = null,
        [Description("Skip files whose name contains this (e.g. Calendar).")] string? exclude = null)
        => McpContext.Run(() => Ops.StartScan(ctx.Jobs, ctx.Sources, ctx.SourceFolder, paths, exclude));

    [McpServerTool(Name = "start_reclassify"),
     Description("Background job: rebuild threads and apply the current rules (manual classifications win). dryRun=true only reports what would move (group transitions and samples).")]
    public string StartReclassify(bool dryRun = false) => McpContext.Run(() => Ops.StartReclassify(ctx.Jobs, dryRun));

    [McpServerTool(Name = "start_verify"),
     Description("Background job: integrity check — reconcile every PST folder with the store (live=true opens the .pst read-only), .eml files, threads and AI coverage; writes Reconciliation_Report_*.xlsx.")]
    public string StartVerify(bool live = true, bool checkFiles = true) => McpContext.Run(() => Ops.StartVerify(ctx.Jobs, ctx.Sources, live, checkFiles));

    [McpServerTool(Name = "start_export"),
     Description("Background job: export KEEP emails into folders (CLIENT/<client>/<project|Chung>, PROJECT/<project>, INTERNAL/<topic>) with Thread_Digest.md, plus Email_Catalog.xlsx and Disposition_Audit_Log.xlsx. scope limits folders and reports to branches of the classification tree.")]
    public string StartExport([Description("Output folder (default: workspace Output).")] string? outputFolder = null,
        bool includePending = false, bool extractAttachments = true,
        [Description("Branches to export, ';'-separated: GROUP[/client|project|topic[/project]], e.g. \"CLIENT/Acme;INTERNAL/HR\". Default: everything.")] string? scope = null)
        => McpContext.Run(() => Ops.StartExport(ctx.Jobs, outputFolder, includePending, extractAttachments, scope));

    [McpServerTool(Name = "start_export_pst"),
     Description("Background job: pack KEEP emails into new PST files, one per group (…_KhachHang.pst, …_DuAn.pst, …_NoiBo.pst) with client/project/topic folders.")]
    public string StartExportPst([Description("Base .pst path (default: workspace Output\\MailVault_Keep_<time>.pst).")] string? path = null,
        bool includePending = false)
        => McpContext.Run(() => Ops.StartExportPst(ctx.Jobs, path, includePending));

    [McpServerTool(Name = "start_export_mbox"),
     Description("Background job: write KEEP emails as standard mbox files (mboxrd) for Thunderbird, Apple Mail or Gmail-style tools — one folder per group and one .mbox file per client / project / topic, in an empty folder.")]
    public string StartExportMbox([Description("Empty output folder (default: workspace Output\\MailVault_Keep_<time>_mbox).")] string? folder = null,
        bool includePending = false)
        => McpContext.Run(() => Ops.StartExportMbox(ctx.Jobs, folder, includePending));

    [McpServerTool(Name = "get_job", ReadOnly = true),
     Description("Status of a job: Running/Succeeded/Failed/Cancelled, stage, done/total, detail, result or error. waitSeconds (1-50) blocks until the job ends or that time passes — call it again while Status is Running; never wait with sleep commands.")]
    public string GetJob(string jobId,
        [Description("Wait up to this many seconds for the job to end (0-50, default 0 = answer at once).")] int waitSeconds = 0, CancellationToken ct = default)
        => McpContext.Run(() =>
        {
            if (ctx.Jobs.Get(jobId) is null) throw new ArgumentException($"Job {jobId} not found.");
            if (waitSeconds <= 0) return ctx.Jobs.Get(jobId);
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var job = ctx.Jobs.Wait(jobId, TimeSpan.FromSeconds(Math.Min(waitSeconds, 50)), ct);
            MailVault.Core.Diagnostics.Perf.Active?.Exclude(System.Diagnostics.Stopwatch.GetElapsedTime(started));
            return job;
        }, ct);

    [McpServerTool(Name = "list_jobs", ReadOnly = true), Description("Recent jobs of this server session.")]
    public string ListJobs() => McpContext.Run(() => ctx.Jobs.List());

    [McpServerTool(Name = "cancel_job"), Description("Cancel a running job (a scan resumes where it stopped next time).")]
    public string CancelJob(string jobId) => McpContext.Run(() => new { Cancelled = ctx.Jobs.Cancel(jobId) });

    // ------------------------------------------------------------------ purge
    [McpServerTool(Name = "purge_deleted", Destructive = true),
     Description("Remove from the WORKSPACE store the .eml files of emails marked DELETE (only fully analysed threads or manual DELETE; never emails in an open legal hold — KeptByLegalHold counts them; refused when retention.purge_enabled=false). Two-phase: without confirmToken it only previews (Emails, Bytes) and returns ConfirmToken for exactly that set of emails. Show the preview to the user; only after explicit approval call again with confirmToken: the database is backed up, then at most the previewed emails are removed (irreversible for the .eml copies; Failed = files that could not be deleted and stay). Source .pst files are never touched.")]
    public string PurgeDeleted([Description("Token from the preview call; omit to preview.")] string? confirmToken = null)
        => McpContext.Run(() => Ops.Purge(confirmToken));
}

[McpServerPromptType]
internal sealed class MailVaultPrompts(McpContext ctx)
{
    [McpServerPrompt(Name = "analyze_batch"), Description("Analyse a batch of MailVault threads with the retention rubric.")]
    public string AnalyzeBatch([Description("How many threads to process in this batch.")] int count = 5) => McpContext.RunText(() =>
        $"Use the MailVault tools to analyse {count} threads. Call claim_threads with count={count}, then for each thread " +
        "apply the rubric below to its Prompt and call submit_analysis. Report a one-line summary per thread at the end.\n\n" +
        ctx.Bridge.Instructions);
}

/// <summary>Guided setup: status checklist, workspace settings (two-phase), setup decisions and the skill texts.</summary>
[McpServerToolType]
internal sealed class SetupTools(McpContext ctx)
{
    private WorkspaceOperations Ops => ctx.Ops;

    [McpServerTool(Name = "get_setup_status", ReadOnly = true),
     Description("Where the workspace setup stands: every step (firm, internal_domains, scan, tag_domains, projects, threshold, retention, analysis) with state Done/Pending/Attention/Skipped, details, the guided skill and tools for it, the next step and the current settings. Call it first in every session.")]
    public string GetSetupStatus(CancellationToken ct = default) => McpContext.Run(() => Ops.SetupStatus(), ct);

    [McpServerTool(Name = "get_overview", ReadOnly = true),
     Description("The whole vault in one call, for a new or returning user (mailvault-start skill): volumes (emails, threads, sources, groups, KEEP/DELETE), setup progress, every work queue (AI scoring per group with estimated tokens, insights, attachment text, search index, meaning vectors, profiles, legal holds), the running job, ranked Recommendations (each with skill, tools, size, estimated tokens and whether it may run unattended) and the unattended-run settings (autorun.*) with recent runs and their measured cost.")]
    public string GetOverview(CancellationToken ct = default) => McpContext.Run(() => Ops.Overview(ctx.Jobs.Running), ct);

    [McpServerTool(Name = "get_settings", ReadOnly = true),
     Description("Workspace path, prompt version, party period margins and every workspace setting (key, value, default, whether it is set, allowed values).")]
    public string GetSettings() => McpContext.Run(() => Ops.Settings());

    [McpServerTool(Name = "update_settings", Idempotent = true),
     Description("Change workspace settings in two phases. First call WITHOUT confirmToken: validates and returns a preview (from → to) plus a confirmToken; nothing changes. Show the preview to the user; only after explicit approval call again with the SAME changes and the confirmToken. Keys, their allowed values and current values: get_settings (every key it lists can be changed here: firm.*, ai.threshold, ai.rubric.*, ai.combine_insights, retention.purge_enabled, holds.thread_scope, attachments.max_mb, semantic.model_dir, autorun.*). Changing the rubric changes the prompt version; offer reanalyze_threads afterwards.")]
    public string UpdateSettings(
        [Description("Settings to change: key → new value, e.g. {\"ai.threshold\": \"3\"}.")] Dictionary<string, string?> changes,
        [Description("Token from the preview call; omit to preview.")] string? confirmToken = null)
        => McpContext.Run(() => Ops.UpdateSettings(changes, confirmToken));

    [McpServerTool(Name = "mark_setup_step", Idempotent = true),
     Description("Record the user's decision on a setup step that is a choice rather than data: projects (done|skipped), service_lines (done|skipped), threshold (done) or retention (done); pending reopens it. Returns the updated setup status.")]
    public string MarkSetupStep([Description("projects, service_lines, threshold or retention.")] string step,
        [Description("done, skipped (projects and service_lines only) or pending.")] string state)
        => McpContext.Run(() => Ops.MarkSetupStep(step, state));

    [McpServerTool(Name = "get_guide", ReadOnly = true),
     Description("The guided skills (step-by-step playbooks for the AI). Without name: the list with descriptions. With name: the full instructions to follow, including reference notes.")]
    public string GetGuide([Description("Skill name, e.g. mailvault-onboarding.")] string? name = null) => McpContext.Run(() =>
        name is null
            ? SkillCatalog.All.Select(s => new { s.Name, s.Description })
            : (object)(SkillCatalog.Find(name)?.FullText() ?? throw new ArgumentException(
                $"Unknown guide '{name}'. Available: {string.Join(", ", SkillCatalog.All.Select(s => s.Name))}.")));
}

/// <summary>Knowledge: ranked full-text search over the archive and reading emails in full.</summary>
[McpServerToolType]
internal sealed class KnowledgeTools(McpContext ctx)
{
    private WorkspaceOperations Ops => ctx.Ops;

    [McpServerTool(Name = "search", ReadOnly = true),
     Description("Ranked full-text search (BM25) of the archive. scope=emails (default): subject, body without quoted replies, sender/recipients and attachment names. scope=attachments: the text inside attachments (PDF, Word, Excel, PowerPoint, text, attached emails; citation E<id>/T<id>#A<ordinal>, read with get_attachment_text). scope=threads: thread subject and AI summary plus all its emails and their attachments, one row per thread; when the meaning index is ready (semantic_status), threads are ranked by keywords AND meaning (mode=auto/hybrid; mode=semantic = meaning only, finds paraphrases and other languages; each hit then shows KeywordRank, SemanticRank, Similarity). Accents are optional (hop dong = hợp đồng). Syntax: words must all match; \"exact phrase\"; a OR b; -word excludes; word* prefix. Snippets mark matches with [ ]. Emails marked DELETE (cold tier) are hidden unless includeCold=true. Each item has a Citation (E<id>/T<id>) to quote in answers.")]
    public string Search(
        [Description("What to look for, e.g. \"chuyển giá\" 2023 or hop dong -mau.")] string query,
        [Description("emails (default), attachments or threads.")] string? scope = null,
        [Description("CLIENT, PROJECT, INTERNAL or UNCLASSIFIED.")] string? group = null,
        [Description("Client name contains.")] string? client = null,
        [Description("Project name contains.")] string? project = null,
        [Description("From this date: yyyy, yyyy-MM or yyyy-MM-dd.")] string? from = null,
        [Description("Up to and including this period: yyyy, yyyy-MM or yyyy-MM-dd.")] string? to = null,
        [Description("Sender address or name contains (emails scope).")] string? sender = null,
        [Description("A participant's domain or address contains this, e.g. delta.vn (emails scope).")] string? domain = null,
        [Description("true = only emails with attachments, false = only without (emails scope).")] bool? hasAttachments = null,
        [Description("Also search emails marked DELETE (cold tier).")] bool includeCold = false,
        [Description("relevance (default), newest or oldest.")] string? sort = null,
        [Description("Page size (1-200).")] int limit = 20,
        [Description("Rows to skip.")] int offset = 0,
        [Description("threads only: auto (default: keywords + meaning when available), keyword, semantic or hybrid.")] string? mode = null,
        [Description("A recipient (To/Cc/Bcc) name, address or domain contains this.")] string? recipient = null, CancellationToken ct = default)
        => McpContext.Run(() => Ops.Search(query, scope, group, client, project, from, to, sender, domain, hasAttachments, includeCold, sort, limit, offset, mode, recipient), ct);

    [McpServerTool(Name = "semantic_status", ReadOnly = true),
     Description("Search by meaning: whether the local embedding model (shipped with the app, or the folder in setting semantic.model_dir) loads, which model, and how many threads have a meaning vector.")]
    public string SemanticStatus() => McpContext.Run(() => Ops.SemanticStatus());

    [McpServerTool(Name = "start_embed"),
     Description("Background job: compute meaning vectors (local model, nothing leaves the computer) for threads without one or whose summary changed; threads fully in the cold tier are skipped unless includeDeleted=true. max limits one run. Returns a job id for get_job.")]
    public string StartEmbed([Description("Stop after this many threads (default: all).")] int? max = null,
        [Description("Also compute vectors for threads whose emails are all DELETE (only found with includeCold). Default false.")] bool includeDeleted = false)
        => McpContext.Run(() => Ops.StartEmbed(ctx.Jobs, max, includeDeleted));

    [McpServerTool(Name = "get_email", ReadOnly = true),
     Description("One email in full: Message-ID, date, from/to/cc, subject, Outlook folder, attachment names, body (with the quoted earlier messages unless includeQuoted=false), its thread and classification, AI score/decision, and the source .pst file(s), folder and item key it was read from.")]
    public string GetEmail([Description("Email id (the E<id> of a citation).")] long emailId,
        [Description("Max characters of body (200-200000).")] int maxChars = 20000,
        [Description("Include the quoted earlier messages in the body.")] bool includeQuoted = true)
        => McpContext.Run(() => Ops.GetEmail(emailId, maxChars, includeQuoted));

    // ------------------------------------------------------------------ service lines
    [McpServerTool(Name = "list_service_lines", ReadOnly = true),
     Description("The firm's service lines (practice areas) with keywords and thread counts. When none exist, also returns a Suggested starting list to propose to the user.")]
    public string ListServiceLines() => McpContext.Run(() => Ops.ListServiceLines());

    [McpServerTool(Name = "upsert_service_line", Idempotent = true),
     Description("Create or update a service line. keywords: comma-separated words/phrases matched (accents optional) in subjects, bodies and AI summaries; folderKeywords: matched in Outlook folder paths. Threads are re-assigned at once. Confirm names and keywords with the user first.")]
    public string UpsertServiceLine(string name, string? keywords = null, string? folderKeywords = null, string? note = null)
        => McpContext.Run(() => Ops.UpsertServiceLine(name, keywords, folderKeywords, note));

    [McpServerTool(Name = "remove_service_line", Destructive = true), Description("Delete a service line and every thread's membership of it.")]
    public string RemoveServiceLine(string name) => McpContext.Run(() => new { Removed = Ops.ServiceLines.Remove(name) });

    [McpServerTool(Name = "set_thread_service_lines", Idempotent = true),
     Description("Assign threads to service lines by hand. mode: add (default), remove, or replace (only these lines).")]
    public string SetThreadServiceLines(long[] threadIds, string[] serviceLines, string? mode = null)
        => McpContext.Run(() => Ops.SetThreadServiceLines(threadIds, serviceLines, mode));

    // ------------------------------------------------------------------ insight pass
    [McpServerTool(Name = "claim_insights"),
     Description("Lease up to `count` (1-10) analysed threads that keep at least one email and need a knowledge insight (none yet, older prompt, or re-analysed). Returns plain text: the instructions (JSON shape and rules) and each thread's prompt with its EmailIds. The batch fits in `maxChars` (default 50000): fewer threads come back when they are long. Optional filters: group, client, project.")]
    public string ClaimInsights([Description("Threads to claim (1-10).")] int count = 3,
        [Description("CLIENT, PROJECT or INTERNAL.")] string? group = null, [Description("Client name contains.")] string? client = null,
        [Description("Size limit of the whole result in characters (10000-3000000, default 50000).")] int? maxChars = null,
        [Description("Project name contains.")] string? project = null,
        [Description("false = leave the instructions out (you already have them from an earlier claim).")] bool instructions = true)
        => McpContext.RunText(() => Ops.ClaimInsights(count, group, client, ctx.Owner, maxChars, project, instructions));

    [McpServerTool(Name = "submit_insights"),
     Description("Save the insight of one claimed thread: Issue, Approach, Outcome, ServiceLines (defined names only), Topics (3-8), Facts [{Kind, Text, Date yyyy-MM-dd|null, Actor, EmailId}] — every fact must cite an EmailId of that thread.")]
    public string SubmitInsights([Description("ThreadId from claim_insights.")] long threadId, ThreadInsight insight)
    {
        return McpContext.RunText(() =>
        {
            try
            {
                var w = Ops.Insights.Submit(threadId, insight, Ops.Channel());
                return w.Count == 0 ? $"OK: insight of thread {threadId} saved." : $"OK with warnings: {string.Join(" ", w)}";
            }
            catch (InsightValidationException ex) { throw new McpException(ex.Message); }
        });
    }

    [McpServerTool(Name = "release_insights"), Description("Return claimed insight threads you could not finish to the queue; they wait (2 h, longer each time) before they are offered ahead of others.")]
    public string ReleaseInsights(long[] threadIds) => McpContext.Run(() => new { Released = Ops.Insights.Defer(threadIds) });

    [McpServerTool(Name = "get_insight", ReadOnly = true),
     Description("The knowledge insight of a thread: issue, approach, outcome, topics, service lines and its cited facts.")]
    public string GetInsight(long threadId) => McpContext.Run(() => (object?)Ops.Insights.Get(threadId) ?? new { ThreadId = threadId, Insight = (object?)null, Note = "No insight yet." });

    // ------------------------------------------------------------------ precedents, timelines, profiles
    [McpServerTool(Name = "find_precedents", ReadOnly = true),
     Description("How similar matters were handled before: ranks thread insights against a question in plain words (any word may match, accents optional; also by meaning when a local embedding model is set up) and returns, per thread, the issue, approach, outcome, topics and key cited facts (positions, decisions, legal references, fees). Optional client / service line filters.")]
    public string FindPrecedents([Description("The question, e.g. 'hoàn thuế GTGT cho dự án đầu tư'.")] string question,
        string? client = null, [Description("Service line name contains.")] string? serviceLine = null,
        [Description("Max results (1-30).")] int limit = 10, CancellationToken ct = default)
        => McpContext.Run(() => Ops.FindPrecedents(question, client, serviceLine, limit), ct);

    [McpServerTool(Name = "get_timeline", ReadOnly = true),
     Description("Dated, cited facts of a client / project / service line in date order (decisions, commitments, deadlines, fees, positions, dispute signals, legal references, deliverables).")]
    public string GetTimeline([Description("client, project or service_line.")] string kind, string name,
        [Description("yyyy-MM-dd")] string? from = null, [Description("yyyy-MM-dd")] string? to = null,
        [Description("Only these fact kinds.")] string[]? kinds = null, int limit = 200, CancellationToken ct = default)
        => McpContext.Run(() => Ops.Knowledge.Timeline(kind, name, MailVault.Core.Search.Period.Start(from), MailVault.Core.Search.Period.LastDay(to), kinds, limit), ct);

    [McpServerTool(Name = "list_topics", ReadOnly = true), Description("Most frequent insight topics, for the whole archive or one client / project / service line.")]
    public string ListTopics(string? kind = null, string? name = null, int limit = 50)
        => McpContext.Run(() => Ops.Knowledge.Topics(kind, name, limit).Select(t => new { t.Topic, t.Threads }));

    [McpServerTool(Name = "list_profiles", ReadOnly = true),
     Description("Clients, projects and service lines that can have a profile: thread count, how many have insights, last activity and the profile status (Missing, Current, Stale = newer insights exist).")]
    public string ListProfiles([Description("client, project or service_line (default all).")] string? kind = null)
        => McpContext.Run(() => Ops.Profiles.Candidates(kind));

    [McpServerTool(Name = "claim_profile", ReadOnly = true),
     Description("Everything needed to write (or update) a profile: scope figures, contacts, service lines, topics, timeline of threads, cited facts, the previous version and the writing Instructions. Write the sections, then call submit_profile.")]
    public string ClaimProfile([Description("client, project or service_line.")] string kind, string name)
        => McpContext.Run(() => Ops.ProfileBrief(kind, name));

    [McpServerTool(Name = "submit_profile"),
     Description("Save a profile (a new version; the previous one is kept). sections: key → Markdown, keys among overview (required), timeline, contacts, recurring_issues, approaches, risks, open_items. Every citation [E<id>/T<id>] or [T<id>] must belong to this client/project/service line.")]
    public string SubmitProfile(string kind, string name, Dictionary<string, string> sections)
        => McpContext.Run(() => Ops.SubmitProfile(kind, name, sections));

    [McpServerTool(Name = "get_profile", ReadOnly = true), Description("A saved profile: sections, version, date and status (Stale when newer insights exist in its scope).")]
    public string GetProfile(string kind, string name) => McpContext.Run(() => Ops.GetProfile(kind, name));

    [McpServerTool(Name = "export_profile"),
     Description("Write a saved profile as a Markdown file or a formatted PDF (default folder: workspace Output\\Profiles). Returns the path.")]
    public string ExportProfile(string kind, string name, string? folder = null,
        [Description("md (default) or pdf.")] string? format = null) => McpContext.Run(() => new { Path = Ops.ExportProfile(kind, name, folder, format) });

    [McpServerTool(Name = "get_attachment_text", ReadOnly = true),
     Description("Attachments of an email. Without ordinal: each attachment's name, type, size and text status (ok, empty = no text layer/no OCR, unsupported, too_large, failed, pending = not read yet). With ordinal (the #A<n> of a citation): the attachment's extracted text.")]
    public string GetAttachmentText(long emailId, [Description("Attachment number (0-based).")] int? ordinal = null,
        [Description("Max characters (200-200000).")] int maxChars = 50000)
        => McpContext.Run(() => Ops.GetAttachmentText(emailId, ordinal, maxChars));

    [McpServerTool(Name = "start_extract_attachments"),
     Description("Background job: read the text of attachments not read yet (PDF text layer, Word, Excel, PowerPoint, text, HTML, attached emails; no OCR), deduplicated by file content, emails kept by the review first. Resumable; new mail is picked up by the next run. maxEmails limits one run. Returns a job id for get_job.")]
    public string StartExtractAttachments([Description("Stop after this many emails (default: all).")] int? maxEmails = null)
        => McpContext.Run(() => Ops.StartExtractAttachments(ctx.Jobs, maxEmails));

    [McpServerTool(Name = "start_reindex"),
     Description("Background job: (re)build the full-text search index from every stored email and thread. Needed once on a workspace created before search existed (get_setup_status step search_index); new mail is indexed automatically. Returns a job id for get_job.")]
    public string StartReindex() => McpContext.Run(() => Ops.StartReindex(ctx.Jobs));
}

/// <summary>Evidence: legal holds, verifiable evidence packs and .eml fingerprints.</summary>
[McpServerToolType]
internal sealed class EvidenceTools(McpContext ctx)
{
    private WorkspaceOperations Ops => ctx.Ops;

    [McpServerTool(Name = "list_holds", ReadOnly = true),
     Description("Legal holds (matters whose emails must be preserved): id, name, matter, reason, who/when created, released or open, number of emails and whole threads held.")]
    public string ListHolds([Description("Include released holds.")] bool includeReleased = true) => McpContext.Run(() => Ops.ListHolds(includeReleased));

    [McpServerTool(Name = "get_hold", ReadOnly = true),
     Description("One hold and the emails it covers (held directly or through a held thread), oldest first, with citations and their stored SHA-256 fingerprint.")]
    public string GetHold(long holdId, [Description("Page size (1-200).")] int limit = 50, int offset = 0)
        => McpContext.Run(() => Ops.GetHold(holdId, limit, offset));

    [McpServerTool(Name = "create_hold"),
     Description("Open a legal hold for a matter (dispute, claim, audit, inquiry). name must be unique, e.g. 'Fee dispute — Delta 2024'; matter = short description; reason = why it is preserved. Confirm the name with the user first.")]
    public string CreateHold(string name, string? matter = null, string? reason = null) => McpContext.Run(() => Ops.CreateHold(name, matter, reason));

    [McpServerTool(Name = "add_to_hold", Idempotent = true),
     Description("Preserve emails and/or whole threads under an open hold (a held thread also covers emails that join it later). Held emails are never purged. Show the user the list (citations, subjects) before adding.")]
    public string AddToHold(long holdId, [Description("Email ids (E<id>).")] long[]? emailIds = null,
        [Description("Thread ids (T<id>): the whole conversation.")] long[]? threadIds = null,
        [Description("Why these items matter (optional).")] string? note = null)
        => McpContext.Run(() => Ops.AddToHold(holdId, emailIds, threadIds, note));

    [McpServerTool(Name = "remove_from_hold", Destructive = true),
     Description("Two-phase: take emails/threads added by mistake out of an open hold. First call without confirmToken previews it; call again with the same arguments and the token only after the user approved. reason is required (audited).")]
    public string RemoveFromHold(long holdId, string reason, long[]? emailIds = null, long[]? threadIds = null, string? confirmToken = null)
        => McpContext.Run(() => Ops.RemoveFromHold(holdId, emailIds, threadIds, reason, confirmToken));

    [McpServerTool(Name = "release_hold", Destructive = true),
     Description("Two-phase: release a hold when its matter is closed, after which its emails may be purged again. First call without confirmToken previews; call again with the same reason and the token only after the user explicitly approved. The hold's history is kept.")]
    public string ReleaseHold(long holdId, string reason, string? confirmToken = null)
        => McpContext.Run(() => Ops.ReleaseHold(holdId, reason, confirmToken));

    [McpServerTool(Name = "delete_hold", Destructive = true),
     Description("Two-phase: delete a RELEASED hold and its item list for good (an open hold must be released first). First call without confirmToken previews; call again with the same reason and the token only after the user explicitly approved. A snapshot stays in the audit log; exported evidence packs are not touched.")]
    public string DeleteHold(long holdId, string reason, string? confirmToken = null)
        => McpContext.Run(() => Ops.DeleteHold(holdId, reason, confirmToken));

    [McpServerTool(Name = "start_evidence_export"),
     Description("Background job: build an evidence pack for a hold and/or emails — byte-identical .eml copies, manifest.json/.csv (SHA-256, Message-ID, date, from/to, subject, attachments, source .pst/folder/item for each email), chain_of_custody.txt and the manifest's own SHA-256. Default folder: workspace Output\\Evidence. Returns a job id for get_job.")]
    public string StartEvidenceExport([Description("Hold to export.")] long? holdId = null,
        [Description("Extra email ids (or instead of a hold).")] long[]? emailIds = null,
        [Description("Output folder (default: workspace Output\\Evidence).")] string? outputFolder = null,
        [Description("Pack name (default: the hold name).")] string? label = null)
        => McpContext.Run(() => Ops.StartEvidenceExport(ctx.Jobs, holdId, emailIds, outputFolder, label));

    [McpServerTool(Name = "verify_evidence", ReadOnly = true),
     Description("Re-check an evidence pack folder: the manifest against manifest.json.sha256 and every .eml against its SHA-256; reports missing, changed or extra files.")]
    public string VerifyEvidence([Description("Folder of the evidence pack.")] string folder) => McpContext.Run(() => Ops.VerifyEvidence(folder));

    [McpServerTool(Name = "start_fingerprint"),
     Description("Background job: record the SHA-256 of stored .eml files that have none yet (stored before fingerprints existed). verifyExisting=true also re-checks recorded fingerprints and lists files that changed or are missing.")]
    public string StartFingerprint(bool verifyExisting = false) => McpContext.Run(() => Ops.StartFingerprint(ctx.Jobs, verifyExisting));
}
