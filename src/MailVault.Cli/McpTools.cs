using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using MailVault.Core;
using MailVault.Core.Agent;
using MailVault.Core.Analysis;
using MailVault.Core.Ingestion;

/// <summary>Services shared by the MCP tools of one server process.</summary>
internal sealed record McpContext(AgentBridge Bridge, WorkspaceOperations Ops, JobManager Jobs, IMailSourceFactory Sources, string SourceFolder)
{
    /// <summary>Compact JSON (tokens matter to the agent), enums as names, nulls omitted.</summary>
    public static readonly JsonSerializerOptions Json = new(AgentBridge.Json)
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string Out(object? value) => JsonSerializer.Serialize(value, Json);

    /// <summary>Runs a tool body; invalid input or a busy workspace becomes a tool error the agent can read.</summary>
    public static string Run(Func<object?> body)
    {
        try { return Out(body()); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            throw new McpException(ex.Message);
        }
    }

    public const string ServerInstructions =
        "Mail Vault CLI — Outlook archive curation (local workspace). Typical workflow: start_scan (PST → store) → list_domains / " +
        "suggest_projects → tag_participants, upsert_project, set_project_parties → start_reclassify → claim_threads / submit_analysis " +
        "(AI scoring with the rubric in the claim Instructions) → search_threads / get_thread / set_disposition (review) → start_export / " +
        "start_export_pst → purge_deleted. Long operations return a job id: poll get_job. Group model: CLIENT/<client>/<recurring project | Chung>, " +
        "PROJECT/<one-off engagement (KH: client)> or internal project, INTERNAL/<topic>. One-off engagements (M&A, due diligence) are " +
        "recognised by their keywords or by their parties within their period. Rules: before changing many rules, tagging in bulk, " +
        "classifying threads by hand or purging, show the user what you intend to do and wait for their confirmation. Never call " +
        "purge_deleted with confirm=true unless the user explicitly approved that purge.";
}

[McpServerToolType]
internal sealed class MailVaultTools(McpContext ctx)
{
    private AgentBridge Bridge => ctx.Bridge;
    private WorkspaceOperations Ops => ctx.Ops;

    // ------------------------------------------------------------------ overview & look-ups
    [McpServerTool(Name = "get_progress", ReadOnly = true), Description("Counts of emails/threads, groups, analysis progress, KEEP/DELETE, open ingest issues and the running job.")]
    public string GetProgress() => McpContext.Run(() => new { Progress = Bridge.Progress(), Running = ctx.Jobs.Running });

    [McpServerTool(Name = "list_sources", ReadOnly = true), Description("Every scanned .pst: status (pending/running/done/partial/failed), item counts, duplicates, errors and the last error.")]
    public string ListSources() => McpContext.Run(() => Ops.ListSources());

    [McpServerTool(Name = "search_threads", ReadOnly = true),
     Description("Find conversation threads. Filters combine (AND). Returns total + a page of threads with group, client, project, AI status and KEEP/DELETE counts.")]
    public string SearchThreads(
        [Description("Text in subject, client, project, topic or AI summary.")] string? text = null,
        [Description("CLIENT, PROJECT, INTERNAL or UNCLASSIFIED.")] string? group = null,
        [Description("AI status: PENDING, LEASED, DONE, FAILED or NEEDS_UPDATE.")] string? status = null,
        [Description("Client name contains.")] string? client = null,
        [Description("Project name contains.")] string? project = null,
        [Description("Threads active on/after this date (yyyy-MM-dd).")] string? from = null,
        [Description("Threads started on/before this date (yyyy-MM-dd).")] string? to = null,
        [Description("A participant's domain or address contains this (e.g. delta.vn).")] string? domain = null,
        [Description("true = only manually classified threads, false = only rule-classified.")] bool? manual = null,
        [Description("Page size (1-200).")] int limit = 50,
        [Description("Rows to skip.")] int offset = 0)
        => McpContext.Run(() => Ops.SearchThreads(text, group, status, client, project, from, to, domain, manual, limit, offset));

    [McpServerTool(Name = "get_thread", ReadOnly = true),
     Description("One thread: classification, participants, AI summary and its emails in order (quote-stripped body truncated to max_chars, score, KEEP/DELETE, rationale). Page long threads with email_offset.")]
    public string GetThread(
        [Description("Thread id.")] long threadId,
        [Description("First email to return (0-based).")] int emailOffset = 0,
        [Description("Emails to return (1-100).")] int emailLimit = 30,
        [Description("Max characters of body per email (200-50000).")] int maxChars = 3000)
        => McpContext.Run(() => Ops.GetThread(threadId, emailOffset, emailLimit, maxChars));

    [McpServerTool(Name = "search_emails", ReadOnly = true), Description("Find individual emails by text (subject/body), sender, participant domain and date range; returns email and thread ids with a snippet.")]
    public string SearchEmails(string? text = null, string? sender = null, string? domain = null,
        [Description("yyyy-MM-dd")] string? from = null, [Description("yyyy-MM-dd")] string? to = null, int limit = 50, int offset = 0)
        => McpContext.Run(() => Ops.SearchEmails(text, sender, domain, from, to, limit, offset));

    [McpServerTool(Name = "get_audit_log", ReadOnly = true), Description("Latest recorded changes: manual KEEP/DELETE, purges, rule changes, manual classifications, threshold changes.")]
    public string GetAuditLog([Description("Entries (1-1000).")] int limit = 100) => McpContext.Run(() => Ops.AuditLog(limit));

    [McpServerTool(Name = "get_settings", ReadOnly = true), Description("Workspace path, KEEP threshold, prompt version and the party period margins.")]
    public string GetSettings() => McpContext.Run(() => Ops.Settings());

    // ------------------------------------------------------------------ rules & tagging
    [McpServerTool(Name = "get_rules", ReadOnly = true), Description("All classification rules: internal domains, clients, neutral parties, projects (kind, client, keywords, period, parties) and internal topics.")]
    public string GetRules() => McpContext.Run(() => Ops.GetRules());

    [McpServerTool(Name = "list_domains", ReadOnly = true),
     Description("External domains (and individual addresses at public mail providers) seen in the emails, with email/thread counts, contact names, sample subjects, a suggested client code and the current tag.")]
    public string ListDomains(
        [Description("Minimum emails per domain.")] int minEmails = 2,
        [Description("Only this current tag: NONE (untagged), CLIENT, INTERNAL, NEUTRAL or PROJECT_PARTY.")] string? tag = null,
        [Description("Text in domain, contact names or subjects.")] string? search = null,
        [Description("Max rows (1-1000).")] int limit = 100)
        => McpContext.Run(() => Ops.ListDomains(minEmails, tag, search, limit));

    [McpServerTool(Name = "tag_participants", Idempotent = true),
     Description("Tag domains/addresses in one batch. tag: CLIENT (client_name required), INTERNAL, NEUTRAL (auditors, vendors, notifications), PROJECT_PARTY (party of one project only: project + role client|target|advisor|counterparty|other; client_name = party name) or NONE (remove). Confirm the list with the user first; then run start_reclassify.")]
    public string TagParticipants([Description("Items to tag.")] TagItem[] items) => McpContext.Run(() => Ops.TagParticipants(items));

    [McpServerTool(Name = "list_projects", ReadOnly = true), Description("Projects with kind (recurring/oneoff/internal), client, keywords, period, parties and how many threads/emails they currently hold.")]
    public string ListProjects() => McpContext.Run(() => Ops.ListProjects());

    [McpServerTool(Name = "upsert_project", Idempotent = true),
     Description("Create or update a project by name. kind: recurring (a regular client's engagement → CLIENT/<client>/<project>; client required), oneoff (M&A, due diligence… → PROJECT/<project> (KH: client), wins over client tags) or internal (all-internal threads). keywords: comma-separated (or a regex with is_regex) matched in subjects/bodies; may be empty if parties identify it. start/end: yyyy-MM-dd (empty string clears). Omitted fields are unchanged.")]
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

    [McpServerTool(Name = "set_internal_topic", Idempotent = true), Description("Create or update an internal topic: keywords (subject/body) and folder_keywords (Outlook folder path), comma-separated.")]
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
     Description("Lease up to `count` (1-20) threads to analyse for 30 minutes. Returns the scoring rubric (Instructions) and, per thread, the Prompt and the EmailIds that must each be assessed (only the new emails for an INCREMENTAL UPDATE).")]
    public string ClaimThreads(
        [Description("Number of threads to claim (1-20).")] int count = 3,
        [Description("Optional group filter: CLIENT, PROJECT or INTERNAL.")] string? group = null)
        => JsonSerializer.Serialize(Bridge.Claim(count, group, "mcp"), AgentBridge.Json);

    [McpServerTool(Name = "submit_analysis"),
     Description("Save the analysis of one claimed thread. Disposition is recomputed from RetentionScore and the configured threshold.")]
    public string SubmitAnalysis(
        [Description("ThreadId from claim_threads.")] long threadId,
        [Description("Analysis with ProblemContext, ProfessionalExchange (list of bullet strings) and EmailAssessments (EmailId, RetentionScore 1-5, Disposition KEEP/DELETE, Rationale).")] ThreadAnalysis analysis)
        => Bridge.Submit(threadId, analysis);

    [McpServerTool(Name = "release_threads"), Description("Return claimed threads you could not analyse to the queue.")]
    public string ReleaseThreads([Description("Thread ids to release.")] long[] threadIds) => Bridge.Release(threadIds);

    [McpServerTool(Name = "retry_failed"), Description("Put threads whose analysis failed back in the queue.")]
    public string RetryFailed() => McpContext.Run(() => Ops.RetryFailed());

    [McpServerTool(Name = "reanalyze_threads"), Description("Analyse whole threads again (e.g. after a rubric change): the summary is dropped and every email is sent at the next claim. Manual KEEP/DELETE decisions are kept.")]
    public string ReanalyzeThreads(long[] threadIds) => McpContext.Run(() => Ops.ReanalyzeThreads(threadIds));

    [McpServerTool(Name = "set_threshold", Idempotent = true), Description("KEEP threshold 1-5 (score >= threshold → KEEP); recomputes every AI disposition, manual decisions untouched.")]
    public string SetThreshold(int threshold) => McpContext.Run(() => Ops.SetThreshold(threshold));

    // ------------------------------------------------------------------ review
    [McpServerTool(Name = "set_disposition", Idempotent = true),
     Description("Manual decision on emails and/or every analysed email of threads: KEEP, DELETE, or AI (remove the manual decision). Give a short reason (audited).")]
    public string SetDisposition(string disposition, long[]? emailIds = null, long[]? threadIds = null, string? reason = null)
        => McpContext.Run(() => Ops.SetDisposition(emailIds, threadIds, disposition, reason));

    // ------------------------------------------------------------------ jobs
    [McpServerTool(Name = "start_scan"),
     Description("Background job: read .pst files (read-only) into the workspace store, then rebuild threads and classify. Default: every .pst of the source folder. Only new mail is read on a rescan. Returns a job id for get_job.")]
    public string StartScan([Description("Specific .pst files or folders (default: the source folder).")] string[]? paths = null,
        [Description("Skip files whose name contains this (e.g. Calendar).")] string? exclude = null)
        => McpContext.Run(() => Ops.StartScan(ctx.Jobs, ctx.Sources, ctx.SourceFolder, paths, exclude));

    [McpServerTool(Name = "start_reclassify"),
     Description("Background job: rebuild threads and apply the current rules (manual classifications win). dry_run=true only reports what would move (group transitions and samples).")]
    public string StartReclassify(bool dryRun = false) => McpContext.Run(() => Ops.StartReclassify(ctx.Jobs, dryRun));

    [McpServerTool(Name = "start_verify"),
     Description("Background job: integrity check — reconcile every PST folder with the store (live=true opens the .pst read-only), .eml files, threads and AI coverage; writes Reconciliation_Report_*.xlsx.")]
    public string StartVerify(bool live = true, bool checkFiles = true) => McpContext.Run(() => Ops.StartVerify(ctx.Jobs, ctx.Sources, live, checkFiles));

    [McpServerTool(Name = "start_export"),
     Description("Background job: export KEEP emails into folders (CLIENT/<client>/<project|Chung>, PROJECT/<project>, INTERNAL/<topic>) with Thread_Digest.md, plus Email_Catalog.xlsx and Disposition_Audit_Log.xlsx.")]
    public string StartExport([Description("Output folder (default: workspace Output).")] string? outputFolder = null,
        bool includePending = false, bool extractAttachments = true)
        => McpContext.Run(() => Ops.StartExport(ctx.Jobs, outputFolder, includePending, extractAttachments));

    [McpServerTool(Name = "start_export_pst"),
     Description("Background job: pack KEEP emails into new PST files, one per group (…_KhachHang.pst, …_DuAn.pst, …_NoiBo.pst) with client/project/topic folders.")]
    public string StartExportPst([Description("Base .pst path (default: workspace Output\\MailVault_Keep_<time>.pst).")] string? path = null,
        bool includePending = false)
        => McpContext.Run(() => Ops.StartExportPst(ctx.Jobs, path, includePending));

    [McpServerTool(Name = "get_job", ReadOnly = true), Description("Status of a job: Running/Succeeded/Failed/Cancelled, stage, done/total, detail, result or error.")]
    public string GetJob(string jobId) => McpContext.Run(() => ctx.Jobs.Get(jobId) ?? throw new ArgumentException($"Job {jobId} not found."));

    [McpServerTool(Name = "list_jobs", ReadOnly = true), Description("Recent jobs of this server session.")]
    public string ListJobs() => McpContext.Run(() => ctx.Jobs.List());

    [McpServerTool(Name = "cancel_job"), Description("Cancel a running job (a scan resumes where it stopped next time).")]
    public string CancelJob(string jobId) => McpContext.Run(() => new { Cancelled = ctx.Jobs.Cancel(jobId) });

    // ------------------------------------------------------------------ purge
    [McpServerTool(Name = "purge_deleted", Destructive = true),
     Description("Remove from the WORKSPACE store the .eml files of emails marked DELETE (only fully analysed threads or manual DELETE). confirm=false (default) only reports how many emails/bytes would go. confirm=true backs up the database first, then deletes — irreversible for the .eml copies; source .pst files are never touched. Only call with confirm=true after the user explicitly approved it.")]
    public string PurgeDeleted(bool confirm = false) => McpContext.Run(() => Ops.Purge(confirm));
}

[McpServerPromptType]
internal sealed class MailVaultPrompts(McpContext ctx)
{
    [McpServerPrompt(Name = "analyze_batch"), Description("Analyse a batch of MailVault threads with the retention rubric.")]
    public string AnalyzeBatch([Description("How many threads to process in this batch.")] int count = 5) =>
        $"Use the MailVault tools to analyse {count} threads. Call claim_threads with count={count}, then for each thread " +
        "apply the rubric below to its Prompt and call submit_analysis. Report a one-line summary per thread at the end.\n\n" +
        ctx.Bridge.Instructions;

    [McpServerPrompt(Name = "tag_domains"), Description("Tag the untagged external domains as clients, internal, neutral or project parties.")]
    public string TagDomains() =>
        "Call list_domains with tag=NONE. Group the domains and propose a tag for each (CLIENT with a client name — use the suggested " +
        "code and contact names; NEUTRAL for auditors, vendors, banks used generally, notifications; PROJECT_PARTY when the domain only " +
        "appears in a one-off engagement such as an M&A or due diligence — check suggest_projects). Present the proposal as a table and " +
        "wait for the user's confirmation or corrections. Then call tag_participants once, then start_reclassify and report the new " +
        "group counts from get_job.";

    [McpServerPrompt(Name = "review_unclassified"), Description("Find threads the rules do not place well and fix them with rules or manual classification.")]
    public string ReviewUnclassified() =>
        "Call search_threads with group=INTERNAL and also with group=UNCLASSIFIED, and look for threads with external participants or " +
        "client/project wording. Read a few with get_thread. Prefer fixing rules (tag_participants, upsert_project, set_project_parties) " +
        "when a pattern repeats; use set_thread_classification only for genuine one-offs, with a note. Propose the changes to the user " +
        "first; after applying them, run start_reclassify (dry_run=true first to show what will move).";

    [McpServerPrompt(Name = "setup_engagement"), Description("Set up a one-off engagement (M&A, due diligence…) with its parties and period.")]
    public string SetupEngagement([Description("Engagement name or code name, if known.")] string? name = null) =>
        (name is null ? "Call suggest_projects to find candidate engagements." : $"Search for '{name}' with search_threads and search_emails.") +
        " For the engagement, identify: a project name (e.g. 'DD - Project Phoenix'), the client, the parties (client, target, " +
        "advisors such as law firms and banks, counterparties — domains or addresses), the period (first/last activity, yyyy-MM-dd) " +
        "and code-name keywords. Present them to the user for confirmation. Then call upsert_project (kind=oneoff), " +
        "set_project_parties, preview_classification on a few sample threads, and start_reclassify.";
}
