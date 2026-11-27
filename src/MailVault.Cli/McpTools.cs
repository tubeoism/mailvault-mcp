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
        "Mail Vault — the user's Outlook email archive as a local, private workspace (PST → deduplicated store → threads → " +
        "classification → AI scoring → review → export). START every session or large task with get_setup_status and follow its " +
        "Next/NextSteps. Guided skills (MCP prompts of the same name; full text via get_guide or resource mailvault://guide/<name>): " +
        "mailvault-onboarding (first-time setup: firm, internal domains, scan, tagging, projects, threshold, retention) and " +
        "mailvault-curate (AI scoring with claim_threads/submit_analysis, review, fixing misclassified threads) and mailvault-research " +
        "(answer professional questions from past correspondence with search/get_thread/get_email, citing E<id>/T<id>), mailvault-evidence " +
        "(legal hold and verifiable evidence packs for a dispute) and mailvault-cleanup (controlled purge of DELETE emails). Ask the user at most " +
        "1-3 questions per turn and offer a recommended default. Group model: CLIENT/<client>/<recurring project | Chung>, " +
        "PROJECT/<one-off engagement (KH: client)> or internal project, INTERNAL/<topic>. Long operations return a job id: poll get_job. " +
        "Safety: update_settings is two-phase (first call previews and returns confirm_token; apply only after the user approves). " +
        "Before changing many rules, tagging in bulk, classifying threads by hand or purging, show the user what you intend and wait " +
        "for confirmation. Never call purge_deleted with confirm=true unless the user explicitly approved that purge. release_hold and remove_from_hold are two-phase like update_settings; never release a hold unless the user says the matter is closed. Source .pst files " +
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
    [McpServerTool(Name = "get_progress", ReadOnly = true), Description("Counts of emails/threads, groups, analysis progress, KEEP/DELETE, open ingest issues and the running job.")]
    public string GetProgress() => McpContext.Run(() => new { Progress = Bridge.Progress(), Running = ctx.Jobs.Running });

    [McpServerTool(Name = "list_sources", ReadOnly = true), Description("Every scanned .pst: status (pending/running/done/partial/failed), item counts, duplicates, errors and the last error.")]
    public string ListSources() => McpContext.Run(() => Ops.ListSources());

    [McpServerTool(Name = "search_threads", ReadOnly = true),
     Description("List/filter conversation threads by classification, status, client, project, period or participant domain (text = simple contains on subject/summary). For finding content by words use `search` instead. Returns total + a page of threads with group, client, project, AI status and KEEP/DELETE counts.")]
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

    [McpServerTool(Name = "search_emails", ReadOnly = true), Description("List individual emails by sender, participant domain and date range (text = simple contains on subject/body, newest first). For ranked full-text search use `search`. Returns email and thread ids with a snippet.")]
    public string SearchEmails(string? text = null, string? sender = null, string? domain = null,
        [Description("yyyy-MM-dd")] string? from = null, [Description("yyyy-MM-dd")] string? to = null, int limit = 50, int offset = 0)
        => McpContext.Run(() => Ops.SearchEmails(text, sender, domain, from, to, limit, offset));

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
     Description("Remove from the WORKSPACE store the .eml files of emails marked DELETE (only fully analysed threads or manual DELETE; never emails in an open legal hold — KeptByLegalHold counts them; refused when retention.purge_enabled=false). confirm=false (default) only reports how many emails/bytes would go. confirm=true backs up the database first, then deletes — irreversible for the .eml copies; source .pst files are never touched. Only call with confirm=true after the user explicitly approved it.")]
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
}

/// <summary>Guided setup: status checklist, workspace settings (two-phase), setup decisions and the skill texts.</summary>
[McpServerToolType]
internal sealed class SetupTools(McpContext ctx)
{
    private WorkspaceOperations Ops => ctx.Ops;

    [McpServerTool(Name = "get_setup_status", ReadOnly = true),
     Description("Where the workspace setup stands: every step (firm, internal_domains, scan, tag_domains, projects, threshold, retention, analysis) with state Done/Pending/Attention/Skipped, details, the guided skill and tools for it, the next step and the current settings. Call it first in every session.")]
    public string GetSetupStatus() => McpContext.Run(() => Ops.SetupStatus());

    [McpServerTool(Name = "get_settings", ReadOnly = true),
     Description("Workspace path, prompt version, party period margins and every workspace setting (key, value, default, whether it is set, allowed values).")]
    public string GetSettings() => McpContext.Run(() => Ops.Settings());

    [McpServerTool(Name = "update_settings", Idempotent = true),
     Description("Change workspace settings in two phases. First call WITHOUT confirm_token: validates and returns a preview (from → to) plus a confirm_token; nothing changes. Show the preview to the user; only after explicit approval call again with the SAME changes and the confirm_token. Keys: firm.name (text), firm.language (vi|en), ai.threshold (1-5, recomputes AI dispositions), retention.purge_enabled (true|false).")]
    public string UpdateSettings(
        [Description("Settings to change: key → new value, e.g. {\"ai.threshold\": \"3\"}.")] Dictionary<string, string?> changes,
        [Description("Token from the preview call; omit to preview.")] string? confirmToken = null)
        => McpContext.Run(() => Ops.UpdateSettings(changes, confirmToken));

    [McpServerTool(Name = "mark_setup_step", Idempotent = true),
     Description("Record the user's decision on a setup step that is a choice rather than data: projects (done|skipped), threshold (done) or retention (done); pending reopens it. Returns the updated setup status.")]
    public string MarkSetupStep([Description("projects, threshold or retention.")] string step,
        [Description("done, skipped (projects only) or pending.")] string state)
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
     Description("Ranked full-text search (BM25) of the archive. scope=emails (default): subject, body without quoted replies, sender/recipients and attachment names. scope=threads: thread subject and AI summary plus all its emails, one row per thread. Accents are optional (hop dong = hợp đồng). Syntax: words must all match; \"exact phrase\"; a OR b; -word excludes; word* prefix. Snippets mark matches with [ ]. Emails marked DELETE (cold tier) are hidden unless include_cold=true. Each item has a Citation (E<id>/T<id>) to quote in answers.")]
    public string Search(
        [Description("What to look for, e.g. \"chuyển giá\" 2023 or hop dong -mau.")] string query,
        [Description("emails (default) or threads.")] string? scope = null,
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
        [Description("Rows to skip.")] int offset = 0)
        => McpContext.Run(() => Ops.Search(query, scope, group, client, project, from, to, sender, domain, hasAttachments, includeCold, sort, limit, offset));

    [McpServerTool(Name = "get_email", ReadOnly = true),
     Description("One email in full: Message-ID, date, from/to/cc, subject, Outlook folder, attachment names, body (with the quoted earlier messages unless include_quoted=false), its thread and classification, AI score/decision, and the source .pst file(s), folder and item key it was read from.")]
    public string GetEmail([Description("Email id (the E<id> of a citation).")] long emailId,
        [Description("Max characters of body (200-200000).")] int maxChars = 20000,
        [Description("Include the quoted earlier messages in the body.")] bool includeQuoted = true)
        => McpContext.Run(() => Ops.GetEmail(emailId, maxChars, includeQuoted));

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
     Description("Two-phase: take emails/threads added by mistake out of an open hold. First call without confirm_token previews it; call again with the same arguments and the token only after the user approved. reason is required (audited).")]
    public string RemoveFromHold(long holdId, string reason, long[]? emailIds = null, long[]? threadIds = null, string? confirmToken = null)
        => McpContext.Run(() => Ops.RemoveFromHold(holdId, emailIds, threadIds, reason, confirmToken));

    [McpServerTool(Name = "release_hold", Destructive = true),
     Description("Two-phase: release a hold when its matter is closed, after which its emails may be purged again. First call without confirm_token previews; call again with the same reason and the token only after the user explicitly approved. The hold's history is kept.")]
    public string ReleaseHold(long holdId, string reason, string? confirmToken = null)
        => McpContext.Run(() => Ops.ReleaseHold(holdId, reason, confirmToken));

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
     Description("Background job: record the SHA-256 of stored .eml files that have none yet (stored before fingerprints existed). verify_existing=true also re-checks recorded fingerprints and lists files that changed or are missing.")]
    public string StartFingerprint(bool verifyExisting = false) => McpContext.Run(() => Ops.StartFingerprint(ctx.Jobs, verifyExisting));
}
