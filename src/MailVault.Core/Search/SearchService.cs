using System.Globalization;
using Dapper;
using MailVault.Core.Data;
using MailVault.Core.Domain;

namespace MailVault.Core.Search;

public enum SearchScope { Emails, Threads }

public enum SearchSort { Relevance, Newest, Oldest }

/// <summary>Filters that narrow a full-text search. Dates are inclusive days (UTC).</summary>
/// <param name="Sender">Part of the sender's name or address (a domain works too).</param>
/// <param name="Recipient">Part of a recipient's name or address in To/Cc/Bcc (a domain works too).</param>
/// <param name="Clients">Exact client names (any of them); with <paramref name="ClientUnlabeled"/> also threads without a client.</param>
/// <param name="Projects">Exact project names (any of them); with <paramref name="ProjectUnlabeled"/> also threads without a project.</param>
public sealed record SearchFilters(
    ThreadGroup? Group = null, string? Client = null, string? Project = null, DateTime? From = null, DateTime? To = null,
    string? Sender = null, string? Domain = null, bool? HasAttachments = null, bool IncludeCold = false,
    string? Recipient = null, IReadOnlyList<string>? Clients = null, bool ClientUnlabeled = false,
    IReadOnlyList<string>? Projects = null, bool ProjectUnlabeled = false)
{
    /// <summary>True when a filter on people (sender, recipient, domain) is set.</summary>
    public bool HasPeople => !string.IsNullOrWhiteSpace(Sender) || !string.IsNullOrWhiteSpace(Recipient) || !string.IsNullOrWhiteSpace(Domain);

    /// <summary>True when any filter narrows the result, so a search without words is still meaningful.</summary>
    public bool Narrows => HasPeople || Group is not null || !string.IsNullOrWhiteSpace(Client) || !string.IsNullOrWhiteSpace(Project)
                           || Clients is { Count: > 0 } || ClientUnlabeled || Projects is { Count: > 0 } || ProjectUnlabeled
                           || From is not null || To is not null || HasAttachments is not null;

    /// <summary>The same filters without the thread labels (group, client, project).</summary>
    internal SearchFilters WithoutThread() => this with
    {
        Group = null, Client = null, Project = null, Clients = null, ClientUnlabeled = false, Projects = null, ProjectUnlabeled = false,
    };
}

/// <param name="Citation">How to cite it in an answer: E&lt;email id&gt;/T&lt;thread id&gt;.</param>
/// <param name="Snippet">Matching passage; the matched words are wrapped in [ ].</param>
/// <param name="Disposition">KEEP / DELETE (effective decision) or null when not analysed.</param>
public sealed record EmailSearchHit(string Citation, long EmailId, long? ThreadId, DateTime? Sent, string From, string Subject,
    string Snippet, string Group, string? Client, string? Project, string? Topic, int? Score, string? Disposition, int Attachments);

/// <param name="MatchingItems">How many places matched: the thread summary and/or its emails.</param>
public sealed record ThreadSearchHit(string Citation, long ThreadId, string Subject, string Snippet, string Group, string? Client,
    string? Project, string? Topic, DateTime? First, DateTime? Last, int Emails, int MatchingItems, bool Analysed);

public sealed record SearchPage<T>(string Query, int Total, int Offset, IReadOnlyList<T> Items, bool IndexComplete);

/// <param name="Citation">E&lt;email id&gt;/T&lt;thread id&gt;#A&lt;ordinal&gt;: the attachment of that email.</param>
public sealed record AttachmentSearchHit(string Citation, long EmailId, long? ThreadId, int Ordinal, string FileName, DateTime? Sent,
    string From, string Subject, string Snippet, string Group, string? Client, string? Project);

/// <summary>
/// Ranked full-text search (SQLite FTS5, BM25) over the emails (subject, quote-stripped body, people, attachment names)
/// and the threads (subject, AI summary and exchange, client/project/topic). Purged emails are never returned; emails the
/// review marked DELETE (the cold tier) only when asked for.
/// </summary>
public sealed class SearchService(Repository repo)
{
    public const string IndexSetting = "search.index";
    public const string IndexVersion = "1";
    public const int MaxPage = 200;
    private const string Hl = "'[', ']', '…', 18";

    // Column weights: a hit in the subject or people counts more than one in a long body.
    private const string EmailRank = "bm25(email_fts, 8.0, 1.0, 3.0, 3.0, 1.0, 1.0, 3.0)";
    private const string ThreadRank = "bm25(thread_fts, 8.0, 3.0, 1.5, 4.0, 4.0, 3.0)";
    // An attachment match counts a little less than one in the email itself (documents are long).
    private const string AttachmentRank = "(bm25(attachment_fts) * 0.8)";

    // Joins used to count and rank matches read only covering indexes (migrations v15/v16): emails.purged and thread_id sit
    // after body_text, so a plain row lookup walks the body's overflow pages — seconds per thousand matches on a cold cache.
    // The planner prefers the rowid lookup, hence INDEXED BY. Snippets and result rows (one page) still read the tables.
    private const string EmailsFast = "emails e INDEXED BY ix_emails_search";
    private const string AssessFast = "assessments a INDEXED BY ix_assess_search_cols";
    private const string AttachFast = "attachments x INDEXED BY ix_attachments_search";

    /// <summary>False while emails stored before the search index existed have not been indexed yet (run <see cref="Rebuild"/>).</summary>
    public bool IndexComplete => repo.GetSetting(IndexSetting) == IndexVersion;

    /// <summary>(Re)builds both indexes from the stored text. Long on a big archive: run it as a job.</summary>
    public void Rebuild()
    {
        using var c = repo.Db.Open();
        c.Execute("INSERT INTO email_fts(email_fts) VALUES('rebuild')", commandTimeout: 0);
        c.Execute("INSERT INTO thread_fts(thread_fts) VALUES('rebuild')", commandTimeout: 0);
        c.Execute("INSERT INTO email_fts(email_fts) VALUES('optimize')", commandTimeout: 0);
        c.Execute("INSERT INTO thread_fts(thread_fts) VALUES('optimize')", commandTimeout: 0);
        // The attachment index grows by small segments as texts are extracted; merging them shortens every attachment search.
        c.Execute("INSERT INTO attachment_fts(attachment_fts) VALUES('optimize')", commandTimeout: 0);
        repo.SetSetting(IndexSetting, IndexVersion);
        repo.RecordAudit("search.reindex", "search", "", "full rebuild");
    }

    public SearchPage<EmailSearchHit> SearchEmails(string query, SearchFilters? filters = null, SearchSort sort = SearchSort.Relevance,
        int limit = 20, int offset = 0)
    {
        using var perfScope = Diagnostics.Perf.Measure("SearchService.SearchEmails");
        var fts = SearchQuery.Build(query);
        var f = filters ?? new SearchFilters();
        var (where, p) = EmailFilters(f);
        p.Add("q", fts);
        p.Add("limit", Math.Clamp(limit, 1, MaxPage));
        p.Add("offset", Math.Max(0, offset));
        var order = sort switch
        {
            SearchSort.Newest => "e.sent_utc DESC, e.id DESC",
            SearchSort.Oldest => "e.sent_utc, e.id",
            _ => "rank, e.sent_utc DESC",
        };
        const string from = """
            FROM email_fts JOIN emails e ON e.id = email_fts.rowid
            LEFT JOIN threads t ON t.id = e.thread_id
            LEFT JOIN assessments a ON a.email_id = e.id
            """;
        var fast = $"FROM email_fts JOIN {EmailsFast} ON e.id = email_fts.rowid"
                   + (UsesThread(f) ? " LEFT JOIN threads t ON t.id = e.thread_id" : "")
                   + $" LEFT JOIN {AssessFast} ON a.email_id = e.id";
        using var c = repo.Db.Open();
        var total = c.ExecuteScalar<int>($"SELECT COUNT(*) {fast} WHERE email_fts MATCH @q AND {where}", p);
        // Page first (ids and rank only), snippets for that page only: snippets of every match would be slow on common words.
        var page = c.Query<long>($"SELECT e.id, {EmailRank} AS rank {fast} WHERE email_fts MATCH @q AND {where} ORDER BY {order} LIMIT @limit OFFSET @offset", p)
            .ToList();
        if (page.Count == 0) return new SearchPage<EmailSearchHit>(fts, total, Math.Max(0, offset), [], IndexComplete);
        // The page is selected on the FTS rowid (pushed into the MATCH), not e.id: otherwise every match is joined to its full
        // email row before the IN filter applies.
        var rows = c.Query<EmailRow>($"""
            SELECT e.id, e.thread_id, e.sent_utc AS sent, e.sender_name, e.sender_address, e.subject, e.attachment_count,
                   snippet(email_fts, -1, {Hl}) AS snippet, t."group" AS grp, t.client_name AS client, t.project_name AS project,
                   t.internal_topic AS topic, a.retention_score AS score, COALESCE(a.override_disposition, a.rule_disposition, a.ai_disposition) AS disp
            {from} WHERE email_fts MATCH @q AND email_fts.rowid IN @ids
            """, new { q = fts, ids = page }).ToDictionary(r => r.Id);
        var items = page.Where(rows.ContainsKey).Select(id => rows[id].ToHit()).ToList();
        return new SearchPage<EmailSearchHit>(fts, total, Math.Max(0, offset), items, IndexComplete);
    }

    /// <summary>Threads whose summary or any of whose emails match; each thread ranked by its best match.</summary>
    public SearchPage<ThreadSearchHit> SearchThreads(string query, SearchFilters? filters = null, SearchSort sort = SearchSort.Relevance,
        int limit = 20, int offset = 0)
    {
        using var perfScope = Diagnostics.Perf.Measure("SearchService.SearchThreads");
        var fts = SearchQuery.Build(query);
        var f = filters ?? new SearchFilters();
        var (emailWhere, p) = EmailFilters(f.WithoutThread());
        var threadWhere = ThreadFilters(f, p);
        p.Add("q", fts);
        p.Add("limit", Math.Clamp(limit, 1, MaxPage));
        p.Add("offset", Math.Max(0, offset));
        var order = sort switch
        {
            SearchSort.Newest => "t.last_sent_utc DESC, t.id DESC",
            SearchSort.Oldest => "t.first_sent_utc, t.id",
            _ => "best.rank, t.last_sent_utc DESC",
        };
        var hits = $"""
            WITH hits AS (
                SELECT rowid AS tid, {ThreadRank} AS rank FROM thread_fts WHERE thread_fts MATCH @q
                UNION ALL
                SELECT e.thread_id, {EmailRank} FROM email_fts JOIN {EmailsFast} ON e.id = email_fts.rowid
                LEFT JOIN {AssessFast} ON a.email_id = e.id
                WHERE email_fts MATCH @q AND e.thread_id IS NOT NULL AND {emailWhere}
                UNION ALL
                SELECT e.thread_id, {AttachmentRank} FROM attachment_fts JOIN {AttachFast} ON x.text_id = attachment_fts.rowid
                JOIN {EmailsFast} ON e.id = x.email_id LEFT JOIN {AssessFast} ON a.email_id = e.id
                WHERE attachment_fts MATCH @q AND e.thread_id IS NOT NULL AND {emailWhere}
            ), best AS (SELECT tid, MIN(rank) AS rank, COUNT(*) AS n FROM hits GROUP BY tid)
            """;
        using var c = repo.Db.Open();
        var total = c.ExecuteScalar<int>($"{hits} SELECT COUNT(*) FROM best JOIN threads t ON t.id = best.tid WHERE {threadWhere}", p);
        var page = c.Query<ThreadRow>($"""
            {hits}
            SELECT t.id, t.subject, t."group" AS grp, t.client_name AS client, t.project_name AS project, t.internal_topic AS topic,
                   t.first_sent_utc AS first, t.last_sent_utc AS last, t.email_count AS emails, best.n AS matches,
                   (t.problem_context IS NOT NULL) AS analysed
            FROM best JOIN threads t ON t.id = best.tid WHERE {threadWhere}
            ORDER BY {order} LIMIT @limit OFFSET @offset
            """, p).ToList();
        if (page.Count == 0) return new SearchPage<ThreadSearchHit>(fts, total, Math.Max(0, offset), [], IndexComplete);

        var ids = page.Select(r => r.Id).ToList();
        var snippets = c.Query<(long Id, string Snippet)>($"SELECT rowid, snippet(thread_fts, -1, {Hl}) FROM thread_fts WHERE thread_fts MATCH @q AND rowid IN @ids",
            new { q = fts, ids }).ToDictionary(x => x.Id, x => x.Snippet);
        var missing = ids.Where(id => !snippets.ContainsKey(id)).ToList();
        if (missing.Count > 0)
            foreach (var (tid, snip) in c.Query<(long Tid, string Snippet)>($"""
                         SELECT e.thread_id, snippet(email_fts, -1, {Hl}) FROM email_fts JOIN {EmailsFast} ON e.id = email_fts.rowid
                         WHERE email_fts MATCH @q AND e.purged = 0 AND e.thread_id IN @missing ORDER BY {EmailRank}
                         """, new { q = fts, missing }))
                snippets.TryAdd(tid, snip);
        missing = ids.Where(id => !snippets.ContainsKey(id)).ToList();
        if (missing.Count > 0)
            foreach (var (tid, file, snip) in c.Query<(long Tid, string File, string Snippet)>($"""
                         SELECT e.thread_id, x.file_name, snippet(attachment_fts, 0, {Hl}) FROM attachment_fts
                         JOIN attachments x ON x.text_id = attachment_fts.rowid JOIN {EmailsFast} ON e.id = x.email_id
                         WHERE attachment_fts MATCH @q AND e.purged = 0 AND e.thread_id IN @missing ORDER BY bm25(attachment_fts)
                         """, new { q = fts, missing }))
                snippets.TryAdd(tid, $"📎 {file}: {snip}");
        var items = page.Select(r => new ThreadSearchHit($"T{r.Id}", r.Id, r.Subject, Clean(snippets.GetValueOrDefault(r.Id)), GroupText(r.Grp),
            r.Client, r.Project, r.Topic, r.First, r.Last, r.Emails, r.Matches, r.Analysed)).ToList();
        return new SearchPage<ThreadSearchHit>(fts, total, Math.Max(0, offset), items, IndexComplete);
    }

    /// <summary>
    /// Emails that pass <paramref name="filters"/> without any words (e.g. everything from a sender or for some clients),
    /// newest or oldest first. Reads the covering people index (v17); only the page's rows are read in full.
    /// </summary>
    public SearchPage<EmailSearchHit> BrowseEmails(SearchFilters filters, SearchSort sort = SearchSort.Newest, int limit = 20, int offset = 0)
    {
        using var perfScope = Diagnostics.Perf.Measure("SearchService.BrowseEmails");
        var (where, p) = BrowseEmailWhere(filters);
        p.Add("limit", Math.Clamp(limit, 1, MaxPage));
        p.Add("offset", Math.Max(0, offset));
        var order = sort == SearchSort.Oldest ? "e.sent_utc, e.id" : "e.sent_utc DESC, e.id DESC";
        var from = "FROM emails e INDEXED BY ix_emails_people"
                   + (UsesThread(filters) ? " LEFT JOIN threads t ON t.id = e.thread_id" : "")
                   + $" LEFT JOIN {AssessFast} ON a.email_id = e.id";
        using var c = repo.Db.Open();
        var total = c.ExecuteScalar<int>($"SELECT COUNT(*) {from} WHERE {where}", p);
        var page = c.Query<long>($"SELECT e.id {from} WHERE {where} ORDER BY {order} LIMIT @limit OFFSET @offset", p).ToList();
        if (page.Count == 0) return new SearchPage<EmailSearchHit>("", total, Math.Max(0, offset), [], IndexComplete);
        var rows = c.Query<EmailRow>("""
            SELECT e.id, e.thread_id, e.sent_utc AS sent, e.sender_name, e.sender_address, e.subject, e.attachment_count,
                   substr(e.body_delta, 1, 240) AS snippet, t."group" AS grp, t.client_name AS client, t.project_name AS project,
                   t.internal_topic AS topic, a.retention_score AS score, COALESCE(a.override_disposition, a.rule_disposition, a.ai_disposition) AS disp
            FROM emails e LEFT JOIN threads t ON t.id = e.thread_id LEFT JOIN assessments a ON a.email_id = e.id
            WHERE e.id IN @ids
            """, new { ids = page }).ToDictionary(r => r.Id);
        var items = page.Where(rows.ContainsKey).Select(id => rows[id].ToHit()).ToList();
        return new SearchPage<EmailSearchHit>("", total, Math.Max(0, offset), items, IndexComplete);
    }

    /// <summary>Threads that pass <paramref name="filters"/> without any words, newest or oldest first.</summary>
    public SearchPage<ThreadSearchHit> BrowseThreads(SearchFilters filters, SearchSort sort = SearchSort.Newest, int limit = 20, int offset = 0)
    {
        using var perfScope = Diagnostics.Perf.Measure("SearchService.BrowseThreads");
        var p = new DynamicParameters();
        var where = ThreadFilters(filters, p);
        p.Add("limit", Math.Clamp(limit, 1, MaxPage));
        p.Add("offset", Math.Max(0, offset));
        var order = sort == SearchSort.Oldest ? "t.first_sent_utc, t.id" : "t.last_sent_utc DESC, t.id DESC";
        using var c = repo.Db.Open();
        var total = c.ExecuteScalar<int>($"SELECT COUNT(*) FROM threads t WHERE {where}", p);
        var rows = c.Query<ThreadRow>($"""
            SELECT t.id, t.subject, t."group" AS grp, t.client_name AS client, t.project_name AS project, t.internal_topic AS topic,
                   t.first_sent_utc AS first, t.last_sent_utc AS last, t.email_count AS emails, 0 AS matches,
                   (t.problem_context IS NOT NULL) AS analysed
            FROM threads t WHERE {where} ORDER BY {order} LIMIT @limit OFFSET @offset
            """, p).ToList();
        var summaries = rows.Count == 0 ? new Dictionary<long, string>()
            : c.Query<(long Id, string? Text)>("SELECT id, substr(problem_context, 1, 240) FROM threads WHERE id IN @ids",
                new { ids = rows.Select(r => r.Id).ToList() }).ToDictionary(x => x.Id, x => x.Text ?? "");
        var items = rows.Select(r => new ThreadSearchHit($"T{r.Id}", r.Id, r.Subject, Clean(summaries.GetValueOrDefault(r.Id)), GroupText(r.Grp),
            r.Client, r.Project, r.Topic, r.First, r.Last, r.Emails, 0, r.Analysed)).ToList();
        return new SearchPage<ThreadSearchHit>("", total, Math.Max(0, offset), items, IndexComplete);
    }

    /// <summary>Like <see cref="EmailFilters"/>, but for a scan of ix_emails_people itself: people conditions inline.</summary>
    private static (string Where, DynamicParameters P) BrowseEmailWhere(SearchFilters f)
    {
        var (where, p) = EmailFilters(f with { Sender = null, Recipient = null, Domain = null });
        if (f.HasPeople) where += " AND " + PeopleWhere(f, p, "e");
        return (where, p);
    }

    /// <summary>Attachments whose text matches (PDF, Word, Excel, PowerPoint, text…), one row per attachment of a live email.</summary>
    public SearchPage<AttachmentSearchHit> SearchAttachments(string query, SearchFilters? filters = null, SearchSort sort = SearchSort.Relevance,
        int limit = 20, int offset = 0)
    {
        using var perfScope = Diagnostics.Perf.Measure("SearchService.SearchAttachments");
        var fts = SearchQuery.Build(query);
        var f = filters ?? new SearchFilters();
        var (where, p) = EmailFilters(f);
        p.Add("q", fts);
        p.Add("limit", Math.Clamp(limit, 1, MaxPage));
        p.Add("offset", Math.Max(0, offset));
        var order = sort switch
        {
            SearchSort.Newest => "e.sent_utc DESC, x.id DESC",
            SearchSort.Oldest => "e.sent_utc, x.id",
            _ => "rank, e.sent_utc DESC",
        };
        const string from = """
            FROM attachment_fts JOIN attachments x ON x.text_id = attachment_fts.rowid JOIN emails e ON e.id = x.email_id
            LEFT JOIN threads t ON t.id = e.thread_id LEFT JOIN assessments a ON a.email_id = e.id
            """;
        var fast = $"FROM attachment_fts JOIN {AttachFast} ON x.text_id = attachment_fts.rowid JOIN {EmailsFast} ON e.id = x.email_id"
                   + (UsesThread(f) ? " LEFT JOIN threads t ON t.id = e.thread_id" : "")
                   + $" LEFT JOIN {AssessFast} ON a.email_id = e.id";
        using var c = repo.Db.Open();
        var total = c.ExecuteScalar<int>($"SELECT COUNT(*) {fast} WHERE attachment_fts MATCH @q AND {where}", p);
        var page = c.Query<(long Id, double Rank)>($"SELECT x.id, bm25(attachment_fts) AS rank {fast} WHERE attachment_fts MATCH @q AND {where} ORDER BY {order} LIMIT @limit OFFSET @offset", p)
            .Select(r => r.Id).ToList();
        if (page.Count == 0) return new SearchPage<AttachmentSearchHit>(fts, total, Math.Max(0, offset), [], IndexComplete);
        var rows = c.Query<AttachmentRow>($"""
            SELECT x.id, x.email_id, x.ordinal, x.file_name, e.thread_id, e.sent_utc AS sent, e.sender_name, e.sender_address, e.subject,
                   snippet(attachment_fts, 0, {Hl}) AS snippet, t."group" AS grp, t.client_name AS client, t.project_name AS project
            {from} WHERE attachment_fts MATCH @q AND attachment_fts.rowid IN (SELECT text_id FROM attachments WHERE id IN @ids) AND x.id IN @ids
            """, new { q = fts, ids = page }).ToDictionary(r => r.Id);
        var items = page.Where(rows.ContainsKey).Select(id => rows[id].ToHit()).ToList();
        return new SearchPage<AttachmentSearchHit>(fts, total, Math.Max(0, offset), items, IndexComplete);
    }

    private sealed class AttachmentRow
    {
        public long Id { get; set; }
        public long EmailId { get; set; }
        public long Ordinal { get; set; }
        public string FileName { get; set; } = "";
        public long? ThreadId { get; set; }
        public DateTime? Sent { get; set; }
        public string? SenderName { get; set; }
        public string? SenderAddress { get; set; }
        public string Subject { get; set; } = "";
        public string? Snippet { get; set; }
        public int? Grp { get; set; }
        public string? Client { get; set; }
        public string? Project { get; set; }

        public AttachmentSearchHit ToHit() => new(
            (ThreadId is { } t ? $"E{EmailId}/T{t}" : $"E{EmailId}") + $"#A{Ordinal}", EmailId, ThreadId, (int)Ordinal, FileName, Sent,
            string.IsNullOrWhiteSpace(SenderName) ? SenderAddress ?? "?" : $"{SenderName} <{SenderAddress}>", Subject, Clean(Snippet),
            Grp is { } g ? GroupText(g) : "UNCLASSIFIED", Client, Project);
    }

    /// <summary>True when <see cref="EmailFilters"/> refers to the thread (t.*), so the query must join threads.</summary>
    private static bool UsesThread(SearchFilters f) =>
        f.Group is not null || !string.IsNullOrWhiteSpace(f.Client) || !string.IsNullOrWhiteSpace(f.Project)
        || f.Clients is { Count: > 0 } || f.ClientUnlabeled || f.Projects is { Count: > 0 } || f.ProjectUnlabeled;

    private static (string Where, DynamicParameters P) EmailFilters(SearchFilters f)
    {
        var p = new DynamicParameters();
        var w = new List<string> { "e.purged = 0" };
        if (!f.IncludeCold) w.Add("(a.email_id IS NULL OR COALESCE(a.override_disposition, a.rule_disposition, a.ai_disposition) <> 1)");
        if (f.Group is { } g) { w.Add("t.\"group\" = @g"); p.Add("g", (int)g); }
        if (!string.IsNullOrWhiteSpace(f.Client)) { w.Add("t.client_name LIKE @client"); p.Add("client", Like(f.Client)); }
        if (!string.IsNullOrWhiteSpace(f.Project)) { w.Add("t.project_name LIKE @project"); p.Add("project", Like(f.Project)); }
        LabelFilters(f, w, p);
        if (f.From is { } from) { w.Add("e.sent_utc >= @from"); p.Add("from", from); }
        if (f.To is { } to) { w.Add("e.sent_utc < @to"); p.Add("to", to.AddDays(1)); }
        // People filters read the covering people index (v17) by id, never the email rows (bodies).
        if (f.HasPeople) w.Add($"e.id IN (SELECT pe.id FROM emails pe INDEXED BY ix_emails_people WHERE pe.purged = 0 AND {PeopleWhere(f, p, "pe")})");
        if (f.HasAttachments is { } att) w.Add(att ? "e.attachment_count > 0" : "e.attachment_count = 0");
        return (string.Join(" AND ", w), p);
    }

    /// <summary>Sender / recipient / domain conditions on the emails aliased <paramref name="a"/> (columns of ix_emails_people).</summary>
    private static string PeopleWhere(SearchFilters f, DynamicParameters p, string a)
    {
        var w = new List<string>();
        if (!string.IsNullOrWhiteSpace(f.Sender))
        {
            w.Add($"({a}.sender_address LIKE @sender OR {a}.sender_name LIKE @sender)");
            p.Add("sender", Like(f.Sender.Trim().TrimStart('@')));
        }
        if (!string.IsNullOrWhiteSpace(f.Recipient))
        {
            w.Add($"({a}.to_list LIKE @rcpt OR {a}.cc_list LIKE @rcpt OR {a}.bcc_list LIKE @rcpt)");
            p.Add("rcpt", Like(f.Recipient.Trim().TrimStart('@')));
        }
        if (!string.IsNullOrWhiteSpace(f.Domain))
        {
            w.Add($"({a}.sender_address LIKE @dom OR {a}.to_list LIKE @dom OR {a}.cc_list LIKE @dom)");
            p.Add("dom", Like(f.Domain.Trim().TrimStart('@')));
        }
        return w.Count == 0 ? "1 = 1" : string.Join(" AND ", w);
    }

    /// <summary>Multi-value client / project labels on the thread aliased t; "unlabeled" matches a thread without the label.</summary>
    private static void LabelFilters(SearchFilters f, List<string> w, DynamicParameters p)
    {
        Label("client_name", "clients", f.Clients, f.ClientUnlabeled);
        Label("project_name", "projects", f.Projects, f.ProjectUnlabeled);

        void Label(string column, string name, IReadOnlyList<string>? values, bool unlabeled)
        {
            var parts = new List<string>();
            if (values is { Count: > 0 }) { parts.Add($"t.{column} IN @{name}"); p.Add(name, values); }
            if (unlabeled) parts.Add($"(t.{column} IS NULL OR t.{column} = '')");
            if (parts.Count > 0) w.Add("(" + string.Join(" OR ", parts) + ")");
        }
    }

    /// <summary>The given threads that pass <paramref name="filters"/>, as hits (no snippet), in the order given.</summary>
    internal IReadOnlyList<ThreadSearchHit> ThreadHits(IReadOnlyList<long> ids, SearchFilters filters)
    {
        if (ids.Count == 0) return [];
        var p = new DynamicParameters(new { ids });
        var where = ThreadFilters(filters, p);
        using var c = repo.Db.Open();
        var rows = c.Query<ThreadRow>($"""
            SELECT t.id, t.subject, t."group" AS grp, t.client_name AS client, t.project_name AS project, t.internal_topic AS topic,
                   t.first_sent_utc AS first, t.last_sent_utc AS last, t.email_count AS emails, 0 AS matches,
                   (t.problem_context IS NOT NULL) AS analysed
            FROM threads t WHERE t.id IN @ids AND {where}
            """, p).ToDictionary(r => r.Id);
        return ids.Where(rows.ContainsKey).Select(id => rows[id])
            .Select(r => new ThreadSearchHit($"T{r.Id}", r.Id, r.Subject, "", GroupText(r.Grp), r.Client, r.Project, r.Topic, r.First, r.Last, r.Emails, 0, r.Analysed))
            .ToList();
    }

    private static string ThreadFilters(SearchFilters f, DynamicParameters p)
    {
        var w = new List<string> { "1 = 1" };
        if (f.Group is { } g) { w.Add("t.\"group\" = @g"); p.Add("g", (int)g); }
        if (!string.IsNullOrWhiteSpace(f.Client)) { w.Add("t.client_name LIKE @client"); p.Add("client", Like(f.Client)); }
        if (!string.IsNullOrWhiteSpace(f.Project)) { w.Add("t.project_name LIKE @project"); p.Add("project", Like(f.Project)); }
        LabelFilters(f, w, p);
        if (f.HasPeople)
            w.Add($"EXISTS (SELECT 1 FROM emails pt INDEXED BY ix_emails_people WHERE pt.purged = 0 AND pt.thread_id = t.id AND {PeopleWhere(f, p, "pt")})");
        if (f.From is { } from) { w.Add("t.last_sent_utc >= @tfrom"); p.Add("tfrom", from); }
        if (f.To is { } to) { w.Add("t.first_sent_utc < @tto"); p.Add("tto", to.AddDays(1)); }
        if (!f.IncludeCold)
            w.Add("""
                NOT (EXISTS (SELECT 1 FROM assessments x WHERE x.thread_id = t.id)
                     AND NOT EXISTS (SELECT 1 FROM assessments x WHERE x.thread_id = t.id AND COALESCE(x.override_disposition, x.rule_disposition, x.ai_disposition) = 0))
                """);
        return string.Join(" AND ", w);
    }

    private static string Like(string s) => "%" + s.Trim() + "%";

    internal static string GroupText(int g) => ((ThreadGroup)g).ToString().ToUpperInvariant();

    private static string Clean(string? snippet) => (snippet ?? "").Replace('\r', ' ').Replace('\n', ' ').Replace("  ", " ").Trim();

    private sealed class EmailRow
    {
        public long Id { get; set; }
        public long? ThreadId { get; set; }
        public DateTime? Sent { get; set; }
        public string? SenderName { get; set; }
        public string? SenderAddress { get; set; }
        public string Subject { get; set; } = "";
        public int AttachmentCount { get; set; }
        public string? Snippet { get; set; }
        public int? Grp { get; set; }
        public string? Client { get; set; }
        public string? Project { get; set; }
        public string? Topic { get; set; }
        public int? Score { get; set; }
        public int? Disp { get; set; }

        public EmailSearchHit ToHit() => new(
            ThreadId is { } t ? $"E{Id}/T{t}" : $"E{Id}", Id, ThreadId, Sent,
            string.IsNullOrWhiteSpace(SenderName) ? SenderAddress ?? "?" : $"{SenderName} <{SenderAddress}>",
            Subject, Clean(Snippet), Grp is { } g ? GroupText(g) : "UNCLASSIFIED", Client, Project, Topic, Score,
            Disp switch { 0 => "KEEP", 1 => "DELETE", _ => null }, AttachmentCount);
    }

    private sealed class ThreadRow
    {
        public long Id { get; set; }
        public string Subject { get; set; } = "";
        public int Grp { get; set; }
        public string? Client { get; set; }
        public string? Project { get; set; }
        public string? Topic { get; set; }
        public DateTime? First { get; set; }
        public DateTime? Last { get; set; }
        public int Emails { get; set; }
        public int Matches { get; set; }
        public bool Analysed { get; set; }
    }

    public static DateTime? ParseDay(string? s) =>
        string.IsNullOrWhiteSpace(s) ? null
        : DateTime.TryParseExact(s.Trim(), ["yyyy-MM-dd", "yyyy-MM", "yyyy"], CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d)
            ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : throw new ArgumentException($"Date '{s}' must be yyyy-MM-dd, yyyy-MM or yyyy.");
}
