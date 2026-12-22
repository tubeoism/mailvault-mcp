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
        "for confirmation. purge_deleted, tag_participants, set_retention_rule, set_threshold, release_hold, remove_from_hold, delete_hold and set_disposition above 20 emails are two-phase like update_settings: never pass the purge confirmToken unless the user explicitly approved that purge; never release a hold unless the user says the matter is closed. Source .pst files " +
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
     Description("Counts of emails, threads, groups, KEEP/DELETE and the running job. With group/client/project: also that scope's scoring queue (claimable, deferred, leased) and its size in emails and tokens.")]
    public string GetProgress(
        [Description("CLIENT, PROJECT or INTERNAL.")] string? group = null,
        string? client = null,
        string? project = null, CancellationToken ct = default)
        => McpContext.Run(() =>
        {
            var filter = new ClaimFilter(AgentBridge.ParseGroup(group), client, project);
            return new { Progress = Bridge.Progress(), Scope = filter.IsEmpty ? null : Bridge.Scope(filter), Running = ctx.Jobs.Running, Agent = Bridge.Channel };
        }, ct);

    [McpServerTool(Name = "list_sources", ReadOnly = true), Description("Every scanned source file: status, item counts, duplicates and the last error.")]
    public string ListSources() => McpContext.Run(() => Ops.ListSources());

    [McpServerTool(Name = "list_ingest_issues", ReadOnly = true),
     Description("Items a scan could not read yet: file, folder, item key, kind (folder, message, eml), error, attempts. The next start_scan retries them; close Outlook first if files are locked.")]
    public string ListIngestIssues([Description("Max 200.")] int limit = 50, int offset = 0)
        => McpContext.Run(() => Ops.ListIngestIssues(limit, offset));

    [McpServerTool(Name = "search_threads", ReadOnly = true),
     Description("List threads by classification, status, client, project, period or participant domain. To find content by words use `search`. Returns total and a page of threads with KEEP/DELETE counts.")]
    public string SearchThreads(
        [Description("Subject, client, project, topic or summary contains.")] string? text = null,
        [Description("CLIENT, PROJECT, INTERNAL or UNCLASSIFIED.")] string? group = null,
        [Description("PENDING, LEASED, DONE or NEEDS_UPDATE.")] string? status = null,
        string? client = null,
        string? project = null,
        [Description("yyyy, yyyy-MM or yyyy-MM-dd.")] string? from = null,
        [Description("Inclusive.")] string? to = null,
        [Description("Participant domain or address contains.")] string? domain = null,
        [Description("true = classified by hand, false = by rule.")] bool? manual = null,
        [Description("Max 200.")] int limit = 50,
        int offset = 0,
        [Description("KEEP or DELETE = has such an email; ALL_DELETE = every decided email is DELETE.")] string? disposition = null,
        [Description("Random sample instead of newest first.")] bool sample = false,
        CancellationToken ct = default)
        => McpContext.Run(() => Ops.SearchThreads(text, group, status, client, project, from, to, domain, manual, limit, offset, disposition, sample), ct);

    [McpServerTool(Name = "get_thread", ReadOnly = true),
     Description("One thread: classification, participants, AI summary and its emails in order (body without quotes, score, KEEP/DELETE, rationale). Page long threads with emailOffset.")]
    public string GetThread(
        long threadId,
        int emailOffset = 0,
        [Description("1-100.")] int emailLimit = 30,
        [Description("Per email (200-50000).")] int maxChars = 3000, CancellationToken ct = default)
        => McpContext.Run(() => Ops.GetThread(threadId, emailOffset, emailLimit, maxChars), ct);

    [McpServerTool(Name = "search_emails", ReadOnly = true), Description("List emails by sender, participant domain and dates, newest first. For ranked full-text search use `search`. Returns ids with a snippet.")]
    public string SearchEmails(string? text = null, string? sender = null, string? domain = null,
        [Description("yyyy, yyyy-MM or yyyy-MM-dd.")] string? from = null, [Description("Inclusive.")] string? to = null, int limit = 50, int offset = 0,
        [Description("To/Cc/Bcc name, address or domain contains.")] string? recipient = null, CancellationToken ct = default)
        => McpContext.Run(() => Ops.SearchEmails(text, sender, domain, from, to, limit, offset, recipient), ct);

    [McpServerTool(Name = "get_audit_log", ReadOnly = true), Description("Latest recorded changes: decisions, purges, rules, classifications, threshold, settings.")]
    public string GetAuditLog([Description("1-1000.")] int limit = 100) => McpContext.Run(() => Ops.AuditLog(limit));

    // ------------------------------------------------------------------ rules & tagging
    [McpServerTool(Name = "get_rules", ReadOnly = true), Description("All classification rules: internal domains, clients, neutral parties, projects and internal topics.")]
    public string GetRules() => McpContext.Run(() => Ops.GetRules());

    [McpServerTool(Name = "list_domains", ReadOnly = true),
     Description("External domains (and addresses at public mail providers) with email/thread counts, contacts, sample subjects, a suggested client code and the current tag.")]
    public string ListDomains(
        int minEmails = 2,
        [Description("NONE (untagged), CLIENT, INTERNAL, NEUTRAL or PROJECT_PARTY.")] string? tag = null,
        [Description("Domain, contact or subject contains.")] string? search = null,
        [Description("1-1000.")] int limit = 100, CancellationToken ct = default)
        => McpContext.Run(() => Ops.ListDomains(minEmails, tag, search, limit), ct);

    [McpServerTool(Name = "tag_participants", Idempotent = true),
     Description("Tag domains/addresses in one batch. tag: CLIENT (client_name required), INTERNAL, NEUTRAL (auditors, vendors, notifications), PROJECT_PARTY (project + role client|target|advisor|counterparty|other; client_name = party name) or NONE (remove). Two-phase. Then run start_reclassify.")]
    public string TagParticipants(TagItem[] items,
        [Description("From the preview; omit to preview.")] string? confirmToken = null)
        => McpContext.Run(() => Ops.TagParticipants(items, confirmToken));

    [McpServerTool(Name = "list_projects", ReadOnly = true), Description("Projects with kind, client, keywords, period, parties and their thread/email counts.")]
    public string ListProjects() => McpContext.Run(() => Ops.ListProjects());

    [McpServerTool(Name = "upsert_project", Idempotent = true),
     Description("Create or update a project by name; omitted fields stay. kind: recurring (a regular client's engagement; client required), oneoff (M&A, due diligence…; wins over client tags) or internal. keywords: comma-separated (or a regex with isRegex), matched in subjects/bodies; may be empty if parties identify it. start/end: yyyy-MM-dd, empty string clears.")]
    public string UpsertProject(string name, string? kind = null, string? client = null, string? keywords = null, bool? isRegex = null,
        string? start = null, string? end = null, string? note = null)
        => McpContext.Run(() => Ops.UpsertProject(new ProjectInput(name, kind, client, keywords, isRegex, start, end, note)));

    [McpServerTool(Name = "remove_project", Destructive = true), Description("Delete a project rule and its parties (threads move at the next reclassification).")]
    public string RemoveProject(string name) => McpContext.Run(() => new { Removed = Ops.RemoveProject(name) });

    [McpServerTool(Name = "set_project_parties", Idempotent = true),
     Description("Add, update or remove parties of a project (domain or address, role client|target|advisor|counterparty|other, display name). They count only for that project within its period (−30/+90 days).")]
    public string SetProjectParties(string project, PartyInput[]? add = null,
        [Description("Domains/addresses.")] string[]? remove = null)
        => McpContext.Run(() => Ops.SetProjectParties(project, add, remove));

    [McpServerTool(Name = "suggest_projects", ReadOnly = true),
     Description("Candidate one-off engagements: bursts of activity of untagged external domains, with code names from subjects, sample threads and the other parties involved.")]
    public string SuggestProjects([Description("Per burst.")] int minThreads = 3,
        [Description("Idle days that end a burst.")] int gapDays = 90, int limit = 20)
        => McpContext.Run(() => Ops.SuggestProjects(minThreads, gapDays, limit));

    [McpServerTool(Name = "set_internal_topic", Idempotent = true), Description("Create or update an internal topic: keywords (subject/body) and folderKeywords (Outlook folder path), comma-separated.")]
    public string SetInternalTopic(string topic, string? keywords = null, string? folderKeywords = null)
        => McpContext.Run(() => Ops.SetInternalTopic(topic, keywords, folderKeywords));

    [McpServerTool(Name = "remove_internal_topic", Destructive = true), Description("Delete an internal topic rule.")]
    public string RemoveInternalTopic(string topic) => McpContext.Run(() => new { Removed = Ops.RemoveInternalTopic(topic) });

    [McpServerTool(Name = "preview_classification", ReadOnly = true), Description("Current vs proposed classification of up to 200 threads; nothing is written.")]
    public string PreviewClassification(long[] threadIds) => McpContext.Run(() => Ops.PreviewClassification(threadIds));

    [McpServerTool(Name = "set_thread_classification", Idempotent = true),
     Description("Classify threads by hand (kept until cleared). CLIENT needs client (project optional); PROJECT needs project; INTERNAL takes an optional topic. Say why in note.")]
    public string SetThreadClassification(long[] threadIds, string group, string? client = null, string? project = null, string? topic = null, string? note = null)
        => McpContext.Run(() => Ops.SetThreadClassification(threadIds, group, client, project, topic, note));

    [McpServerTool(Name = "clear_thread_classification", Idempotent = true), Description("Remove manual classifications; the rules apply again at once.")]
    public string ClearThreadClassification(long[] threadIds) => McpContext.Run(() => Ops.ClearThreadClassification(threadIds));

    // ------------------------------------------------------------------ AI analysis
    [McpServerTool(Name = "claim_threads"),
     Description("Lease threads to score for 30 minutes, as plain text: the rubric (INSTRUCTIONS) and per thread its prompt and the EmailIds to assess (only new emails for an INCREMENTAL UPDATE; at most 150 per part). Fewer threads come back when they are long; a single long one is cut (TRUNCATED).")]
    public string ClaimThreads(
        [Description("1-20.")] int count = 3,
        [Description("CLIENT, PROJECT or INTERNAL.")] string? group = null,
        [Description("Size of the whole result (10000-8000000, default 50000).")] int? maxChars = null,
        [Description("false once you have the rubric from an earlier claim.")] bool instructions = true,
        [Description("Name contains.")] string? client = null,
        [Description("Name contains.")] string? project = null,
        long[]? threadIds = null)
        => McpContext.RunText(() => AgentBridge.FormatText(Bridge.ClaimIn(count,
            new ClaimFilter(AgentBridge.ParseGroup(group), client, project, threadIds), ctx.Owner, maxChars, instructions)));

    [McpServerTool(Name = "submit_analysis"),
     Description("Save the analysis of one claimed thread. An EmailId outside the thread is an error (nothing saved, lease kept: fix and resubmit). Skipped EmailIds: the reply starts with PARTIAL and the thread returns to the queue for them.")]
    public string SubmitAnalysis(
        long threadId,
        ThreadAnalysis analysis)
        => McpContext.RunText(() => Bridge.Submit(threadId, analysis, ctx.Owner));

    [McpServerTool(Name = "release_threads"),
     Description("Return claimed threads you could not analyse; they wait (2 h, longer each time) before being offered ahead of others.")]
    public string ReleaseThreads(long[] threadIds,
        [Description("too_long, error or out_of_scope.")] string? reason = null)
        => McpContext.RunText(() => Bridge.Release(threadIds, reason));

    [McpServerTool(Name = "record_autorun"),
     Description("Unattended runs: go/no-go and bookkeeping. start opens a run: RunId, Proceed (false = stop now), Reason and limits from the autorun.* settings and the usage you pass; check decides again with fresh usage (after each batch); finish records what was done. Usage = the AI tool's plan usage as you read it; omit what you do not know.")]
    public string RecordAutorun(
        [Description("start, check or finish.")] string action,
        [Description("check/finish: from start.")] long? runId = null,
        [Description("Percent used of the current window (e.g. 5-hour limit).")] double? windowPercent = null,
        [Description("Percent used of the week.")] double? weeklyPercent = null,
        [Description("ISO 8601 with offset.")] string? weeklyResetsAt = null,
        [Description("ISO 8601 with offset.")] string? windowResetsAt = null,
        [Description("start: comma-separated (default autorun.tasks).")] string? tasks = null,
        [Description("finish: threads scored.")] int threadsDone = 0,
        int emailsDone = 0,
        int insightsDone = 0,
        [Description("finish: done, budget, time, queue_empty or error.")] string? stopReason = null,
        [Description("One line, no email content.")] string? note = null)
        => McpContext.Run(() =>
        {
            static DateTime? When(string? s) => DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var d) ? d.UtcDateTime : null;
            var usage = windowPercent is null && weeklyPercent is null && weeklyResetsAt is null ? null
                : new AutorunUsage(windowPercent, weeklyPercent, When(weeklyResetsAt), When(windowResetsAt));
            var usageJson = usage is null ? null : JsonSerializer.Serialize(new { windowPercent, weeklyPercent, weeklyResetsAt, windowResetsAt });
            return Ops.RecordAutorun(action, runId, usage, usageJson, tasks, threadsDone, emailsDone, insightsDone, stopReason, note);
        });

    [McpServerTool(Name = "reanalyze_threads"), Description("Score whole threads again (e.g. after a rubric change). Manual KEEP/DELETE decisions are kept.")]
    public string ReanalyzeThreads(long[] threadIds) => McpContext.Run(() => Ops.ReanalyzeThreads(threadIds));

    [McpServerTool(Name = "list_retention_rules", ReadOnly = true),
     Description("Retention rules, the KEEP threshold and the scoring criteria (meaning of each score, extra criteria, prompt version).")]
    public string ListRetentionRules() => McpContext.Run(() => Ops.ListRetentionRules());

    [McpServerTool(Name = "set_retention_rule"),
     Description("Add a rule applied without the AI: action KEEP or DELETE; kind group (CLIENT|PROJECT|INTERNAL), client, project, sender (address or domain with sub-domains), subject (words, accents ignored) or attachment (extensions like 'pdf, docx'; empty = any). Manual decisions win, then KEEP over DELETE. Two-phase: the preview counts matches and changed decisions.")]
    public string SetRetentionRule(string action, string kind, string? value = null, string? note = null,
        [Description("From the preview; omit to preview.")] string? confirmToken = null)
        => McpContext.Run(() => Ops.SetRetentionRule(action, kind, value, note, confirmToken));

    [McpServerTool(Name = "remove_retention_rule", Destructive = true), Description("Delete a retention rule; its emails fall back to the AI score.")]
    public string RemoveRetentionRule(long id) => McpContext.Run(() => Ops.RemoveRetentionRule(id));

    [McpServerTool(Name = "set_threshold", Idempotent = true), Description("KEEP threshold 1-5 (score >= threshold → KEEP); manual decisions and rules stay. Two-phase: the preview shows how many decisions flip.")]
    public string SetThreshold(int threshold, [Description("From the preview; omit to preview.")] string? confirmToken = null)
        => McpContext.Run(() => Ops.SetThreshold(threshold, confirmToken));

    // ------------------------------------------------------------------ review
    [McpServerTool(Name = "set_disposition", Idempotent = true),
     Description("Manual decision on emails and/or every analysed email of threads: KEEP, DELETE, or AI (remove the manual decision). Give a short reason (audited). Two-phase above 20 emails (threads expanded).")]
    public string SetDisposition(string disposition, long[]? emailIds = null, long[]? threadIds = null, string? reason = null,
        [Description("From the preview; omit to preview.")] string? confirmToken = null)
        => McpContext.Run(() => Ops.SetDisposition(emailIds, threadIds, disposition, reason, confirmToken));

    // ------------------------------------------------------------------ jobs
    [McpServerTool(Name = "start_scan"),
     Description("Job: read .pst, .ost and .mbox files (read-only) into the workspace, then rebuild threads and classify. Default: the workspace source list. A rescan reads only new mail.")]
    public string StartScan([Description("Files or folders (with sub-folders).")] string[]? paths = null,
        [Description("Skip files whose name contains this.")] string? exclude = null)
        => McpContext.Run(() => Ops.StartScan(ctx.Jobs, ctx.Sources, ctx.SourceFolder, paths, exclude));

    [McpServerTool(Name = "start_reclassify"),
     Description("Job: rebuild threads and apply the current rules (manual classifications win). dryRun=true only reports what would move.")]
    public string StartReclassify(bool dryRun = false) => McpContext.Run(() => Ops.StartReclassify(ctx.Jobs, dryRun));

    [McpServerTool(Name = "start_verify"),
     Description("Job: integrity check of every PST folder (live=true opens the .pst read-only), .eml files, threads and AI coverage; writes Reconciliation_Report_*.xlsx.")]
    public string StartVerify(bool live = true, bool checkFiles = true) => McpContext.Run(() => Ops.StartVerify(ctx.Jobs, ctx.Sources, live, checkFiles));

    [McpServerTool(Name = "start_export"),
     Description("Job: export KEEP emails into folders by group/client/project/topic with Thread_Digest.md, plus Email_Catalog.xlsx and Disposition_Audit_Log.xlsx.")]
    public string StartExport([Description("Default: workspace Output.")] string? outputFolder = null,
        bool includePending = false, bool extractAttachments = true,
        [Description("Branches GROUP[/client|project|topic[/project]], e.g. \"CLIENT/Acme;INTERNAL/HR\". Default: everything.")] string? scope = null)
        => McpContext.Run(() => Ops.StartExport(ctx.Jobs, outputFolder, includePending, extractAttachments, scope));

    [McpServerTool(Name = "start_export_pst"),
     Description("Job: pack KEEP emails into new PST files, one per group, with client/project/topic folders.")]
    public string StartExportPst([Description("New .pst file (default: in workspace Output).")] string? path = null,
        bool includePending = false)
        => McpContext.Run(() => Ops.StartExportPst(ctx.Jobs, path, includePending));

    [McpServerTool(Name = "start_export_mbox"),
     Description("Job: write KEEP emails as mbox files (Thunderbird, Apple Mail…), one per client/project/topic.")]
    public string StartExportMbox([Description("Empty folder (default: in workspace Output).")] string? folder = null,
        bool includePending = false)
        => McpContext.Run(() => Ops.StartExportMbox(ctx.Jobs, folder, includePending));

    [McpServerTool(Name = "get_job", ReadOnly = true),
     Description("Status of a job: Running/Succeeded/Failed/Cancelled, progress, result or error.")]
    public string GetJob(string jobId,
        [Description("Wait for the end, up to 50 s; repeat while Running.")] int waitSeconds = 0, CancellationToken ct = default)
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
     Description("Delete the WORKSPACE .eml copies of emails marked DELETE (fully analysed threads or manual DELETE; never emails in an open legal hold; refused when retention.purge_enabled=false). Irreversible; source .pst files are never touched. Two-phase: the preview (Emails, Bytes, KeptByLegalHold) returns a token for exactly that set; pass it only after the user explicitly approved this purge.")]
    public string PurgeDeleted([Description("From the preview; omit to preview.")] string? confirmToken = null)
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
     Description("Setup checklist: every step with its state, details, guided skill and tools, the next step and the current settings. Call it first in every session.")]
    public string GetSetupStatus(CancellationToken ct = default) => McpContext.Run(() => Ops.SetupStatus(), ct);

    [McpServerTool(Name = "get_overview", ReadOnly = true),
     Description("The whole vault in one call: volumes, setup progress, every work queue with estimated tokens, the running job, ranked Recommendations (skill, tools, size, whether it may run unattended) and recent unattended runs.")]
    public string GetOverview(CancellationToken ct = default) => McpContext.Run(() => Ops.Overview(ctx.Jobs.Running), ct);

    [McpServerTool(Name = "get_settings", ReadOnly = true),
     Description("Workspace path, prompt version and every workspace setting (key, value, default, allowed values).")]
    public string GetSettings() => McpContext.Run(() => Ops.Settings());

    [McpServerTool(Name = "update_settings", Idempotent = true),
     Description("Change workspace settings (keys and allowed values: get_settings). Two-phase: the preview shows from → to. Changing ai.rubric.* changes the prompt version; offer reanalyze_threads afterwards.")]
    public string UpdateSettings(
        [Description("key → new value, e.g. {\"ai.threshold\": \"3\"}.")] Dictionary<string, string?> changes,
        [Description("From the preview; omit to preview.")] string? confirmToken = null)
        => McpContext.Run(() => Ops.UpdateSettings(changes, confirmToken));

    [McpServerTool(Name = "mark_setup_step", Idempotent = true),
     Description("Record the user's decision on a setup step that is a choice rather than data. Returns the updated setup status.")]
    public string MarkSetupStep([Description("projects, service_lines, threshold or retention.")] string step,
        [Description("done, skipped (projects, service_lines only) or pending (reopen).")] string state)
        => McpContext.Run(() => Ops.MarkSetupStep(step, state));

    [McpServerTool(Name = "get_guide", ReadOnly = true),
     Description("The guided skills (playbooks for the AI): the list, or with name the full instructions to follow.")]
    public string GetGuide([Description("e.g. mailvault-onboarding.")] string? name = null) => McpContext.Run(() =>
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
     Description("Ranked full-text search. scope=emails (default): subject, body without quotes, people, attachment names; attachments: text inside them (read with get_attachment_text); threads: subject, AI summary, emails and attachments, one row per thread, ranked by keywords and meaning when the meaning index is ready. All words must match; \"exact phrase\"; a OR b; -word; prefix*; accents optional. Emails marked DELETE are hidden unless includeCold=true. Quote each item's Citation (E<id>/T<id>) in answers.")]
    public string Search(
        [Description("e.g. \"chuyển giá\" 2023 or hop dong -mau.")] string query,
        string? scope = null,
        [Description("CLIENT, PROJECT, INTERNAL or UNCLASSIFIED.")] string? group = null,
        string? client = null,
        string? project = null,
        [Description("yyyy, yyyy-MM or yyyy-MM-dd.")] string? from = null,
        [Description("Inclusive.")] string? to = null,
        [Description("Name or address contains (emails scope).")] string? sender = null,
        [Description("Participant domain or address contains (emails scope).")] string? domain = null,
        [Description("Emails scope.")] bool? hasAttachments = null,
        [Description("Also emails marked DELETE.")] bool includeCold = false,
        [Description("relevance (default), newest or oldest.")] string? sort = null,
        [Description("Max 200.")] int limit = 20,
        int offset = 0,
        [Description("threads scope: auto (default), keyword, semantic (meaning only: paraphrases, other languages) or hybrid.")] string? mode = null,
        [Description("To/Cc/Bcc name, address or domain contains.")] string? recipient = null, CancellationToken ct = default)
        => McpContext.Run(() => Ops.Search(query, scope, group, client, project, from, to, sender, domain, hasAttachments, includeCold, sort, limit, offset, mode, recipient), ct);

    [McpServerTool(Name = "semantic_status", ReadOnly = true),
     Description("Search by meaning: whether the local model loads, which one, and how many threads have a vector.")]
    public string SemanticStatus() => McpContext.Run(() => Ops.SemanticStatus());

    [McpServerTool(Name = "start_embed"),
     Description("Job: compute meaning vectors (local model) for threads without one or whose summary changed.")]
    public string StartEmbed([Description("Threads (default all).")] int? max = null,
        [Description("Also threads whose emails are all DELETE.")] bool includeDeleted = false)
        => McpContext.Run(() => Ops.StartEmbed(ctx.Jobs, max, includeDeleted));

    [McpServerTool(Name = "get_email", ReadOnly = true),
     Description("One email in full: headers, folder, attachment names, body, thread, classification, score/decision and the source file and item it was read from.")]
    public string GetEmail([Description("E<id> of a citation.")] long emailId,
        [Description("200-200000.")] int maxChars = 20000,
        [Description("Keep quoted earlier messages.")] bool includeQuoted = true)
        => McpContext.Run(() => Ops.GetEmail(emailId, maxChars, includeQuoted));

    // ------------------------------------------------------------------ service lines
    [McpServerTool(Name = "list_service_lines", ReadOnly = true),
     Description("Service lines (practice areas) with keywords and thread counts; when none exist, a Suggested list to propose.")]
    public string ListServiceLines() => McpContext.Run(() => Ops.ListServiceLines());

    [McpServerTool(Name = "upsert_service_line", Idempotent = true),
     Description("Create or update a service line. keywords: comma-separated, matched (accents optional) in subjects, bodies and summaries; folderKeywords: in Outlook folder paths. Threads are re-assigned at once. Confirm with the user first.")]
    public string UpsertServiceLine(string name, string? keywords = null, string? folderKeywords = null, string? note = null)
        => McpContext.Run(() => Ops.UpsertServiceLine(name, keywords, folderKeywords, note));

    [McpServerTool(Name = "remove_service_line", Destructive = true), Description("Delete a service line and every thread's membership of it.")]
    public string RemoveServiceLine(string name) => McpContext.Run(() => new { Removed = Ops.ServiceLines.Remove(name) });

    [McpServerTool(Name = "set_thread_service_lines", Idempotent = true),
     Description("Assign threads to service lines by hand. mode: add (default), remove or replace.")]
    public string SetThreadServiceLines(long[] threadIds, string[] serviceLines, string? mode = null)
        => McpContext.Run(() => Ops.SetThreadServiceLines(threadIds, serviceLines, mode));

    // ------------------------------------------------------------------ insight pass
    [McpServerTool(Name = "claim_insights"),
     Description("Lease analysed threads that keep at least one email and need an insight, as plain text: the instructions (JSON shape, rules) and each thread's prompt with its EmailIds. Fewer threads come back when they are long.")]
    public string ClaimInsights([Description("1-10.")] int count = 3,
        [Description("CLIENT, PROJECT or INTERNAL.")] string? group = null, string? client = null,
        [Description("Size of the whole result (10000-3000000, default 50000).")] int? maxChars = null,
        string? project = null,
        [Description("false once you have them from an earlier claim.")] bool instructions = true)
        => McpContext.RunText(() => Ops.ClaimInsights(count, group, client, ctx.Owner, maxChars, project, instructions));

    [McpServerTool(Name = "submit_insights"),
     Description("Save the insight of one claimed thread: defined ServiceLines only, 3-8 Topics, Facts with Date yyyy-MM-dd or null; every fact must cite an EmailId of that thread.")]
    public string SubmitInsights(long threadId, ThreadInsight insight)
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

    [McpServerTool(Name = "release_insights"), Description("Return claimed insight threads you could not finish; they wait (2 h, longer each time) before being offered ahead of others.")]
    public string ReleaseInsights(long[] threadIds) => McpContext.Run(() => new { Released = Ops.Insights.Defer(threadIds) });

    [McpServerTool(Name = "get_insight", ReadOnly = true),
     Description("The insight of a thread: issue, approach, outcome, topics, service lines and cited facts.")]
    public string GetInsight(long threadId) => McpContext.Run(() => (object?)Ops.Insights.Get(threadId) ?? new { ThreadId = threadId, Insight = (object?)null, Note = "No insight yet." });

    // ------------------------------------------------------------------ precedents, timelines, profiles
    [McpServerTool(Name = "find_precedents", ReadOnly = true),
     Description("How similar matters were handled before: ranks thread insights against a question in plain words and returns issue, approach, outcome, topics and key cited facts per thread.")]
    public string FindPrecedents([Description("e.g. 'hoàn thuế GTGT cho dự án đầu tư'.")] string question,
        string? client = null, string? serviceLine = null,
        [Description("1-30.")] int limit = 10, CancellationToken ct = default)
        => McpContext.Run(() => Ops.FindPrecedents(question, client, serviceLine, limit), ct);

    [McpServerTool(Name = "get_timeline", ReadOnly = true),
     Description("Dated, cited facts of a client, project or service line in date order.")]
    public string GetTimeline([Description("client, project or service_line.")] string kind, string name,
        [Description("yyyy, yyyy-MM or yyyy-MM-dd.")] string? from = null, [Description("Inclusive.")] string? to = null,
        [Description("decision, commitment, deadline, fee, position, dispute_signal, legal_ref, deliverable (default all).")] string[]? kinds = null, int limit = 200, CancellationToken ct = default)
        => McpContext.Run(() => Ops.Knowledge.Timeline(kind, name, MailVault.Core.Search.Period.Start(from), MailVault.Core.Search.Period.LastDay(to), kinds, limit), ct);

    [McpServerTool(Name = "list_topics", ReadOnly = true), Description("Most frequent insight topics of the archive or of one client, project or service line.")]
    public string ListTopics(string? kind = null, string? name = null, int limit = 50)
        => McpContext.Run(() => Ops.Knowledge.Topics(kind, name, limit).Select(t => new { t.Topic, t.Threads }));

    [McpServerTool(Name = "list_profiles", ReadOnly = true),
     Description("Clients, projects and service lines that can have a profile: threads, insights, last activity, profile status (Missing, Current, Stale).")]
    public string ListProfiles([Description("client, project or service_line (default all).")] string? kind = null)
        => McpContext.Run(() => Ops.Profiles.Candidates(kind));

    [McpServerTool(Name = "claim_profile", ReadOnly = true),
     Description("Everything needed to write or update a profile: figures, contacts, topics, timeline, cited facts, the previous version and the writing Instructions. Then call submit_profile.")]
    public string ClaimProfile([Description("client, project or service_line.")] string kind, string name)
        => McpContext.Run(() => Ops.ProfileBrief(kind, name));

    [McpServerTool(Name = "submit_profile"),
     Description("Save a new version of a profile. sections: key → Markdown; keys overview (required), timeline, contacts, recurring_issues, approaches, risks, open_items. Every citation [E<id>/T<id>] or [T<id>] must belong to this scope.")]
    public string SubmitProfile(string kind, string name, Dictionary<string, string> sections)
        => McpContext.Run(() => Ops.SubmitProfile(kind, name, sections));

    [McpServerTool(Name = "get_profile", ReadOnly = true), Description("A saved profile: sections, version, date and status.")]
    public string GetProfile(string kind, string name) => McpContext.Run(() => Ops.GetProfile(kind, name));

    [McpServerTool(Name = "export_profile"),
     Description("Write a saved profile as Markdown or PDF (default folder: Output\\Profiles). Returns the path.")]
    public string ExportProfile(string kind, string name, string? folder = null,
        [Description("md (default) or pdf.")] string? format = null) => McpContext.Run(() => new { Path = Ops.ExportProfile(kind, name, folder, format) });

    [McpServerTool(Name = "get_attachment_text", ReadOnly = true),
     Description("Attachments of an email. Without ordinal: name, type, size and text status of each. With ordinal (the #A<n> of a citation): its extracted text.")]
    public string GetAttachmentText(long emailId, [Description("0-based.")] int? ordinal = null,
        [Description("200-200000.")] int maxChars = 50000)
        => McpContext.Run(() => Ops.GetAttachmentText(emailId, ordinal, maxChars));

    [McpServerTool(Name = "start_extract_attachments"),
     Description("Job: read the text of attachments not read yet (PDF text layer, Office, text, HTML, attached emails; no OCR). Resumable.")]
    public string StartExtractAttachments([Description("Default all.")] int? maxEmails = null)
        => McpContext.Run(() => Ops.StartExtractAttachments(ctx.Jobs, maxEmails));

    [McpServerTool(Name = "start_reindex"),
     Description("Job: rebuild the full-text index. Needed once on a workspace older than search (setup step search_index); new mail is indexed automatically.")]
    public string StartReindex() => McpContext.Run(() => Ops.StartReindex(ctx.Jobs));
}

/// <summary>Evidence: legal holds, verifiable evidence packs and .eml fingerprints.</summary>
[McpServerToolType]
internal sealed class EvidenceTools(McpContext ctx)
{
    private WorkspaceOperations Ops => ctx.Ops;

    [McpServerTool(Name = "list_holds", ReadOnly = true),
     Description("Legal holds: id, name, matter, reason, dates, open or released, emails and threads held.")]
    public string ListHolds(bool includeReleased = true) => McpContext.Run(() => Ops.ListHolds(includeReleased));

    [McpServerTool(Name = "get_hold", ReadOnly = true),
     Description("One hold and the emails it covers, oldest first, with citations and stored SHA-256.")]
    public string GetHold(long holdId, [Description("Max 200.")] int limit = 50, int offset = 0)
        => McpContext.Run(() => Ops.GetHold(holdId, limit, offset));

    [McpServerTool(Name = "create_hold"),
     Description("Open a legal hold for a matter (dispute, claim, audit). name must be unique; reason = why it is preserved. Confirm the name with the user first.")]
    public string CreateHold(string name, string? matter = null, string? reason = null) => McpContext.Run(() => Ops.CreateHold(name, matter, reason));

    [McpServerTool(Name = "add_to_hold", Idempotent = true),
     Description("Preserve emails and/or whole threads under an open hold; held emails are never purged. Show the user the list before adding.")]
    public string AddToHold(long holdId, long[]? emailIds = null,
        [Description("Whole conversations, including emails that join later.")] long[]? threadIds = null,
        [Description("Why they matter.")] string? note = null)
        => McpContext.Run(() => Ops.AddToHold(holdId, emailIds, threadIds, note));

    [McpServerTool(Name = "remove_from_hold", Destructive = true),
     Description("Take emails/threads added by mistake out of an open hold; reason is required (audited). Two-phase.")]
    public string RemoveFromHold(long holdId, string reason, long[]? emailIds = null, long[]? threadIds = null, string? confirmToken = null)
        => McpContext.Run(() => Ops.RemoveFromHold(holdId, emailIds, threadIds, reason, confirmToken));

    [McpServerTool(Name = "release_hold", Destructive = true),
     Description("Release a hold when its matter is closed; its emails may then be purged. The history is kept. Two-phase, only when the user says the matter is closed.")]
    public string ReleaseHold(long holdId, string reason, string? confirmToken = null)
        => McpContext.Run(() => Ops.ReleaseHold(holdId, reason, confirmToken));

    [McpServerTool(Name = "delete_hold", Destructive = true),
     Description("Delete a RELEASED hold and its item list for good (a snapshot stays in the audit log). Two-phase.")]
    public string DeleteHold(long holdId, string reason, string? confirmToken = null)
        => McpContext.Run(() => Ops.DeleteHold(holdId, reason, confirmToken));

    [McpServerTool(Name = "start_evidence_export"),
     Description("Job: evidence pack for a hold and/or emails: byte-identical .eml copies, manifest with SHA-256 and source of each email, chain_of_custody.txt.")]
    public string StartEvidenceExport(long? holdId = null,
        [Description("With or instead of a hold.")] long[]? emailIds = null,
        [Description("Default: Output\\Evidence.")] string? outputFolder = null,
        [Description("Default: the hold name.")] string? label = null)
        => McpContext.Run(() => Ops.StartEvidenceExport(ctx.Jobs, holdId, emailIds, outputFolder, label));

    [McpServerTool(Name = "verify_evidence", ReadOnly = true),
     Description("Re-check an evidence pack: the manifest and every .eml against their SHA-256; reports missing, changed or extra files.")]
    public string VerifyEvidence(string folder) => McpContext.Run(() => Ops.VerifyEvidence(folder));

    [McpServerTool(Name = "start_fingerprint"),
     Description("Job: record the SHA-256 of stored .eml files that have none; verifyExisting=true also re-checks the recorded ones.")]
    public string StartFingerprint(bool verifyExisting = false) => McpContext.Run(() => Ops.StartFingerprint(ctx.Jobs, verifyExisting));
}
