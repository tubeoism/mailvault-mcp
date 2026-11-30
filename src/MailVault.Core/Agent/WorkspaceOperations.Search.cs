using Dapper;
using MailVault.Core.Domain;
using MailVault.Core.Search;

namespace MailVault.Core.Agent;

public sealed record EmailSource(string Pst, string Folder, string SourceKey);

/// <summary>One email in full: headers, body, attachments, classification, AI assessment and where it was read from.</summary>
public sealed record EmailDetail(string Citation, long Id, long? ThreadId, string? MessageId, string? InReplyTo, DateTime? Sent,
    string From, string To, string Cc, string Subject, string? Folder, IReadOnlyList<string> Attachments, string Body, bool BodyTruncated,
    bool QuotedTextIncluded, string? ThreadSubject, string? Group, string? Client, string? Project, string? Topic, int? Score,
    string? Disposition, string? Rationale, IReadOnlyList<EmailSource> Sources, string? EmlPath, bool EmlAvailable, bool Purged);

/// <summary>Full-text search (knowledge toolset) and reading one email in full.</summary>
public sealed partial class WorkspaceOperations
{
    public SearchService SearchIndex => new(repo);

    /// <summary>Ranked search for emails or threads; see <see cref="SearchQuery"/> for the query syntax.</summary>
    public ToolResult Search(string query, string? scope = null, string? group = null, string? client = null, string? project = null,
        string? from = null, string? to = null, string? sender = null, string? domain = null, bool? hasAttachments = null,
        bool includeCold = false, string? sort = null, int limit = 20, int offset = 0, string? mode = null, string? recipient = null)
    {
        var m = mode?.Trim().ToLowerInvariant() switch
        {
            null or "" or "auto" => "auto",
            "keyword" or "keywords" or "hybrid" or "semantic" or "meaning" => mode.Trim().ToLowerInvariant(),
            _ => throw new ArgumentException("mode must be auto, keyword, semantic or hybrid."),
        };
        var filters = new SearchFilters(ParseGroupFilter(group), client, project, SearchService.ParseDay(from), EndOfPeriod(to),
            sender, domain, hasAttachments, includeCold, recipient);
        var s = sort?.Trim().ToLowerInvariant() switch
        {
            null or "" or "relevance" => SearchSort.Relevance,
            "newest" => SearchSort.Newest,
            "oldest" => SearchSort.Oldest,
            _ => throw new ArgumentException("sort must be relevance, newest or oldest."),
        };
        var svc = SearchIndex;
        object page;
        int total, shown;
        bool complete;
        IReadOnlyList<string> citations;
        switch (scope?.Trim().ToLowerInvariant())
        {
            case "threads" or "thread":
                // auto: the model (seconds to load) is only loaded when vectors exist for it (checked without loading).
                var useMeaning = m is "semantic" or "meaning" or "hybrid"
                                 || (m == "auto" && s == SearchSort.Relevance && Semantic.SemanticService.Status(repo) is { ModelReady: true, Embedded: > 0 });
                if (useMeaning)
                {
                    var sem = Semantic.SemanticService.ForWorkspace(repo);
                    if (!sem.Ready) throw new InvalidOperationException(Semantic.SemanticService.Configured(repo).Problem + " Use mode=keyword, or set semantic.model_dir.");
                    var hp = sem.SearchThreads(query, filters, keyword: m is not ("semantic" or "meaning"), semantic: true, limit, offset);
                    (page, total, shown, complete, citations) = (hp, hp.Total, hp.Items.Count, hp.IndexComplete, hp.Items.Select(i => i.Thread.Citation).ToList());
                    break;
                }
                var tp = svc.SearchThreads(query, filters, s, limit, offset);
                (page, total, shown, complete, citations) = (tp, tp.Total, tp.Items.Count, tp.IndexComplete, tp.Items.Select(i => i.Citation).ToList());
                break;
            case "attachments" or "attachment" or "files" when m is "semantic" or "meaning":
            case null or "" or "emails" or "email" when m is "semantic" or "meaning":
                throw new ArgumentException("Search by meaning works on scope=threads; use keywords for emails and attachments.");
            case "attachments" or "attachment" or "files":
                var ap = svc.SearchAttachments(query, filters, s, limit, offset);
                (page, total, shown, complete, citations) = (ap, ap.Total, ap.Items.Count, ap.IndexComplete, ap.Items.Select(i => i.Citation).ToList());
                break;
            case null or "" or "emails" or "email":
                var ep = svc.SearchEmails(query, filters, s, limit, offset);
                (page, total, shown, complete, citations) = (ep, ep.Total, ep.Items.Count, ep.IndexComplete, ep.Items.Select(i => i.Citation).ToList());
                break;
            default:
                throw new ArgumentException("scope must be emails, threads or attachments.");
        }
        var warnings = new List<string>();
        if (!complete) warnings.Add("The search index is still incomplete: emails stored before it existed are not searchable yet. Run start_reindex (a background job) once.");
        if (!includeCold) warnings.Add("Emails marked DELETE (cold tier) are hidden; pass include_cold=true to search them too.");
        var att = new Attachments.AttachmentService(repo, workspace).Progress();
        if (att.Pending > 0 && scope?.Trim().ToLowerInvariant() is "attachments" or "attachment" or "files" or "threads" or "thread")
            warnings.Add($"{att.Pending:N0} email(s) with attachments have not been read yet: their attachment text is not searchable (start_extract_attachments).");
        var next = new List<string>();
        if (total == 0) next.Add("No match: try fewer or other words, the other scope, include_cold=true, or a wider period.");
        else
        {
            next.Add("Read the relevant results with get_thread (whole conversation) or get_email (one email in full) before answering; cite them as E<id>/T<id>.");
            if (offset + shown < total) next.Add($"{total - offset - shown} more result(s): call again with offset={offset + shown}.");
        }
        return new ToolResult(page, warnings, next, citations);
    }

    /// <summary>The end of a period typed as yyyy, yyyy-MM or yyyy-MM-dd (the last day it covers).</summary>
    private static DateTime? EndOfPeriod(string? s)
    {
        var d = SearchService.ParseDay(s);
        if (d is null) return null;
        var t = s!.Trim();
        return t.Length == 4 ? d.Value.AddYears(1).AddDays(-1) : t.Length == 7 ? d.Value.AddMonths(1).AddDays(-1) : d;
    }

    public EmailDetail GetEmail(long emailId, int maxChars = 20_000, bool includeQuoted = true)
    {
        maxChars = Math.Clamp(maxChars, 200, 200_000);
        using var c = repo.Db.Open();
        var e = c.QuerySingleOrDefault<EmailDetailRow>("""
            SELECT e.id, e.thread_id, e.message_id, e.in_reply_to, e.sent_utc AS sent, e.sender_name, e.sender_address, e.to_list, e.cc_list,
                   e.subject, e.folder_path AS folder, e.attachment_names, e.body_text, e.body_delta, e.eml_path, e.purged,
                   t.subject AS thread_subject, t."group" AS grp, t.client_name AS client, t.project_name AS project, t.internal_topic AS topic,
                   a.retention_score AS score, COALESCE(a.override_disposition, a.rule_disposition, a.ai_disposition) AS disp, a.rationale
            FROM emails e LEFT JOIN threads t ON t.id = e.thread_id LEFT JOIN assessments a ON a.email_id = e.id
            WHERE e.id = @emailId
            """, new { emailId }) ?? throw new ArgumentException($"Email {emailId} not found.");
        var sources = c.Query<EmailSource>("""
            SELECT s.path AS pst, o.folder_path AS folder, o.source_key AS sourcekey
            FROM email_occurrences o JOIN sources s ON s.id = o.source_id WHERE o.email_id = @emailId ORDER BY s.path, o.folder_path
            """, new { emailId }).ToList();
        var body = (includeQuoted ? e.BodyText : e.BodyDelta) ?? "";
        if (string.IsNullOrEmpty(body)) body = e.BodyDelta ?? "";
        var cut = body.Length > maxChars;
        var eml = string.IsNullOrEmpty(e.EmlPath) ? null : e.EmlPath;
        return new EmailDetail(e.ThreadId is { } t ? $"E{e.Id}/T{t}" : $"E{e.Id}", e.Id, e.ThreadId, e.MessageId, e.InReplyTo, e.Sent,
            string.IsNullOrWhiteSpace(e.SenderName) ? e.SenderAddress ?? "?" : $"{e.SenderName} <{e.SenderAddress}>",
            e.ToList ?? "", e.CcList ?? "", e.Subject, e.Folder,
            (e.AttachmentNames ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            cut ? body[..maxChars] : body, cut, includeQuoted, e.ThreadSubject, e.Grp is { } g ? SearchService.GroupText(g) : null,
            e.Client, e.Project, e.Topic, e.Score, e.Disp switch { 0 => "KEEP", 1 => "DELETE", _ => null }, e.Rationale, sources,
            eml, eml is not null && File.Exists(workspace.Resolve(eml)), e.Purged);
    }

    /// <summary>Background job: indexes every stored email and thread for full-text search (needed once after upgrading).</summary>
    public JobInfo StartReindex(JobManager jobs) => jobs.Start("reindex", (progress, ct) =>
    {
        progress.Report(new Ingestion.PipelineProgress("Building the search index", "", 0, 1));
        SearchIndex.Rebuild();
        var s = repo.GetStats();
        return new { Indexed = true, s.Emails, s.Threads };
    });

    private sealed class EmailDetailRow
    {
        public long Id { get; set; }
        public long? ThreadId { get; set; }
        public string? MessageId { get; set; }
        public string? InReplyTo { get; set; }
        public DateTime? Sent { get; set; }
        public string? SenderName { get; set; }
        public string? SenderAddress { get; set; }
        public string? ToList { get; set; }
        public string? CcList { get; set; }
        public string Subject { get; set; } = "";
        public string? Folder { get; set; }
        public string? AttachmentNames { get; set; }
        public string? BodyText { get; set; }
        public string? BodyDelta { get; set; }
        public string? EmlPath { get; set; }
        public bool Purged { get; set; }
        public string? ThreadSubject { get; set; }
        public int? Grp { get; set; }
        public string? Client { get; set; }
        public string? Project { get; set; }
        public string? Topic { get; set; }
        public int? Score { get; set; }
        public int? Disp { get; set; }
        public string? Rationale { get; set; }
    }
}
