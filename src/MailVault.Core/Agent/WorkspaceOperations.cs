using System.Globalization;
using System.Text.RegularExpressions;
using Dapper;
using MailVault.Core.Analysis;
using MailVault.Core.Classification;
using MailVault.Core.Data;
using MailVault.Core.Domain;
using MailVault.Core.Export;
using MailVault.Core.Ingestion;
using MailVault.Core.Integrity;

namespace MailVault.Core.Agent;

// ---------------------------------------------------------------------------------------------- DTOs (JSON for agents)
public sealed record Page<T>(int Total, int Offset, IReadOnlyList<T> Items);

public sealed class ThreadRow
{
    public long Id { get; set; }
    public string Subject { get; set; } = "";
    public string Group { get; set; } = "";
    public string? Client { get; set; }
    public string? Project { get; set; }
    public string? ProjectKind { get; set; }
    public string? Topic { get; set; }
    public bool Manual { get; set; }
    public DateTime? First { get; set; }
    public DateTime? Last { get; set; }
    public int Emails { get; set; }
    public string Status { get; set; } = "";
    public int? MaxScore { get; set; }
    public int Keep { get; set; }
    public int Delete { get; set; }
}

/// <summary>Raw row of the thread queries (numeric group/status), mapped to <see cref="ThreadRow"/>.</summary>
internal sealed class ThreadRowRaw
{
    public long Id { get; set; }
    public string Subject { get; set; } = "";
    public int Grp { get; set; }
    public string? Client { get; set; }
    public string? Project { get; set; }
    public string? ProjectKind { get; set; }
    public string? Topic { get; set; }
    public long Manual { get; set; }
    public DateTime? First { get; set; }
    public DateTime? Last { get; set; }
    public int Emails { get; set; }
    public int St { get; set; }
    public int? MaxScore { get; set; }
    public int Keep { get; set; }
    public int Delete { get; set; }
    // read for one thread only (GetThread)
    public string? ProblemContext { get; set; }
    public string? ProfessionalExchangeJson { get; set; }
    public string? ClassOverrideNote { get; set; }

    public ThreadRow ToRow() => new()
    {
        Id = Id, Subject = Subject, Group = ((ThreadGroup)Grp).ToString().ToUpperInvariant(), Client = Client, Project = Project,
        ProjectKind = ProjectKind, Topic = Topic, Manual = Manual != 0, First = First, Last = Last, Emails = Emails,
        Status = (AnalysisStatus)St switch
        {
            AnalysisStatus.Pending => "PENDING", AnalysisStatus.Leased => "LEASED", AnalysisStatus.Done => "DONE",
            AnalysisStatus.NeedsUpdate => "NEEDS_UPDATE", _ => ((AnalysisStatus)St).ToString().ToUpperInvariant(),
        },
        MaxScore = MaxScore, Keep = Keep, Delete = Delete,
    };
}

public sealed record EmailView(long Id, DateTime? Sent, string From, string To, string Cc, string Subject, string Attachments,
    string Body, bool BodyTruncated, int? Score, string? Disposition, bool ManualDisposition, string? Rationale, string? AssessmentSource);

public sealed record ThreadView(ThreadRow Thread, IReadOnlyList<string> Participants, string? ProblemContext,
    IReadOnlyList<string> ProfessionalExchange, string? ManualNote, int EmailOffset, IReadOnlyList<EmailView> Emails);

public sealed record EmailHit(long Id, long? ThreadId, DateTime? Sent, string From, string Subject, string Snippet);

public sealed record TagItem(string Key, string Tag, string? ClientName = null, string? Project = null, string? Role = null);

public sealed record ProjectInput(string Name, string? Kind = null, string? Client = null, string? Keywords = null, bool? IsRegex = null,
    string? Start = null, string? End = null, string? Note = null);

public sealed record PartyInput(string Pattern, string? Role = null, string? Name = null);

public sealed record ProjectView(string Name, string Kind, string? Client, string Keywords, bool IsRegex, string? Start, string? End,
    string? Note, IReadOnlyList<PartyInput> Parties, int Threads, int Emails);

public sealed record ProjectSuggestion(string Key, string Period, int Threads, int Emails, IReadOnlyList<string> CodeNames,
    IReadOnlyList<string> SampleSubjects, IReadOnlyList<long> SampleThreadIds, IReadOnlyList<string> OtherExternalKeys);

public sealed record ClassificationChange(long ThreadId, string Subject, string Current, string Proposed, bool Manual);

/// <summary>
/// purge_deleted result. Preview (Purged=false): Emails/Bytes that would go and the ConfirmToken to apply exactly that set.
/// Applied: Emails = removed, Failed = .eml files that could not be deleted (left untouched, retried next time).
/// </summary>
public sealed record PurgePreview(int Emails, long Bytes, int BlockedByPendingThreads, bool Purged, string? Backup, int KeptByLegalHold = 0,
    string? ConfirmToken = null, int ExpiresInMinutes = 0, int Failed = 0);

/// <summary>
/// Everything an agent (MCP / CLI) can do with a workspace besides claim/submit: look things up, maintain the classification
/// rules (clients, engagements and their parties, topics), classify threads by hand, review dispositions and purge.
/// Writes are short SQLite transactions recorded in <c>audit_log</c>; long operations go through <see cref="JobManager"/>.
/// </summary>
public sealed partial class WorkspaceOperations(Repository repo, Workspace workspace)
{
    /// <summary>The AI tool calling (claude-code, claude-desktop, antigravity…), recorded on insights and profiles.</summary>
    public Func<string> Channel { get; set; } = () => "cli";

    public const int MaxPage = 200;

    // ================================================================================== look-ups
    public IReadOnlyList<SourceInfo> ListSources() => repo.GetSources();

    public sealed record IngestIssue(long Id, string Source, string Folder, string SourceKey, string Kind, string Message, long Attempts,
        string FirstUtc, string LastUtc);

    /// <summary>
    /// Items a scan could not read yet (open issues): why the scan step shows "needs attention". kind = folder (the whole
    /// folder unreadable), message (one item) or eml (read, but its .eml could not be written). A later scan retries them.
    /// </summary>
    public Page<IngestIssue> ListIngestIssues(int limit = 50, int offset = 0)
    {
        using var c = repo.Db.Open();
        var total = c.ExecuteScalar<int>("SELECT COUNT(*) FROM ingest_issues WHERE resolved_utc IS NULL");
        var rows = c.Query<IngestIssue>("""
            SELECT i.id AS Id, s.path AS Source, i.folder_path AS Folder, i.source_key AS SourceKey, i.kind AS Kind, i.message AS Message,
                   i.attempts AS Attempts, i.first_utc AS FirstUtc, i.last_utc AS LastUtc
            FROM ingest_issues i JOIN sources s ON s.id = i.source_id
            WHERE i.resolved_utc IS NULL ORDER BY i.last_utc DESC, i.id DESC LIMIT @limit OFFSET @offset
            """, new { limit = Math.Clamp(limit, 1, MaxPage), offset = Math.Max(0, offset) }).ToList();
        return new Page<IngestIssue>(total, Math.Max(0, offset), rows);
    }

    public Page<ThreadRow> SearchThreads(string? text = null, string? group = null, string? status = null, string? client = null,
        string? project = null, string? from = null, string? to = null, string? domain = null, bool? manual = null,
        int limit = 50, int offset = 0, string? disposition = null, bool sample = false)
    {
        var g = ParseGroupFilter(group);
        int? st = status?.Trim().ToUpperInvariant() switch
        {
            null or "" => null,
            "PENDING" => 0, "LEASED" => 1, "DONE" or "ANALYSED" or "ANALYZED" => 2, "NEEDS_UPDATE" or "NEEDSUPDATE" => 5,
            _ => throw new ArgumentException("status must be PENDING, LEASED, DONE or NEEDS_UPDATE."),
        };
        var tw = new ThreadWhere()
            .Group(g).Status(st).Text(text).ClientContains(client).ProjectContains(project)
            .Period(MailVault.Core.Search.Period.Start(from), MailVault.Core.Search.Period.LastDay(to))
            .Manual(manual).Domain(domain).Disposition(disposition);
        var p = tw.Parameters;
        var filter = "WHERE " + tw.Sql;
        p.Add("limit", Math.Clamp(limit, 1, MaxPage));
        p.Add("offset", Math.Max(0, offset));
        using var c = repo.Db.Open();
        var total = c.ExecuteScalar<int>($"SELECT COUNT(*) FROM threads t {filter}", p);
        var rows = c.Query<ThreadRowRaw>($"""
            SELECT t.id, t.subject, t."group" AS grp, t.client_name AS client, t.project_name AS project, t.project_kind AS project_kind,
                   t.internal_topic AS topic, (t.class_override_group IS NOT NULL) AS manual, t.first_sent_utc AS first,
                   t.last_sent_utc AS last, t.email_count AS emails, t.analysis_status AS st,
                   (SELECT MAX(retention_score) FROM assessments a WHERE a.thread_id=t.id) AS max_score,
                   (SELECT COUNT(*) FROM assessments a WHERE a.thread_id=t.id AND {SqlText.FinalA}=0) AS keep,
                   (SELECT COUNT(*) FROM assessments a WHERE a.thread_id=t.id AND {SqlText.FinalA}=1) AS "delete"
            FROM threads t {filter}
            ORDER BY {(sample ? "random()" : "t.last_sent_utc DESC, t.id DESC")} LIMIT @limit OFFSET @offset
            """, p).Select(r => r.ToRow()).ToList();
        return new Page<ThreadRow>(total, Math.Max(0, offset), rows);
    }

    public ThreadView GetThread(long threadId, int emailOffset = 0, int emailLimit = 30, int maxChars = 3000)
    {
        var t = SearchThreadById(threadId) ?? throw new ArgumentException($"Thread {threadId} not found.");
        maxChars = Math.Clamp(maxChars, 200, 50_000);
        var (participants, page) = repo.GetThreadPage(threadId, Math.Max(0, emailOffset), Math.Clamp(emailLimit, 1, 100), maxChars);
        var emails = page.Select(x =>
        {
            var e = x.Email;
            var body = e.BodyDelta ?? "";
            var cut = body.Length > maxChars;
            var a = x.Assessment;
            return new EmailView(e.Id, e.SentUtc,
                string.IsNullOrWhiteSpace(e.SenderName) ? e.SenderAddress ?? "?" : $"{e.SenderName} <{e.SenderAddress}>",
                Text.TextNormalizer.Truncate(e.ToList, 400), Text.TextNormalizer.Truncate(e.CcList, 400), e.Subject, e.AttachmentNames,
                cut ? body[..maxChars] : body, cut, a?.RetentionScore,
                a is null ? null : a.EffectiveDisposition == Disposition.Keep ? "KEEP" : "DELETE",
                a?.OverrideDisposition is not null, a?.Rationale, a?.Source);
        }).ToList();
        return new ThreadView(t.ToRow(), participants, t.ProblemContext, AnalysisValidator.ParseExchange(t.ProfessionalExchangeJson),
            t.ClassOverrideNote, Math.Max(0, emailOffset), emails);
    }

    private ThreadRowRaw? SearchThreadById(long id)
    {
        using var c = repo.Db.Open();
        return c.QuerySingleOrDefault<ThreadRowRaw>("""
            SELECT t.id, t.subject, t."group" AS grp, t.client_name AS client, t.project_name AS project, t.project_kind AS project_kind,
                   t.internal_topic AS topic, (t.class_override_group IS NOT NULL) AS manual, t.first_sent_utc AS first,
                   t.last_sent_utc AS last, t.email_count AS emails, t.analysis_status AS st,
                   t.problem_context, t.professional_exchange_json, t.class_override_note
            FROM threads t WHERE t.id=@id
            """, new { id });
    }

    /// <summary>
    /// Emails by words (full-text index, newest first, DELETE emails included) and/or sender, domain and dates. Without
    /// words only the people index is read (v17), never the bodies; a LIKE scan of the bodies is the fallback while the
    /// full-text index is incomplete.
    /// </summary>
    public Page<EmailHit> SearchEmails(string? text = null, string? sender = null, string? domain = null, string? from = null,
        string? to = null, int limit = 50, int offset = 0, string? recipient = null)
    {
        using var perfScope = Diagnostics.Perf.Measure("WorkspaceOperations.SearchEmails");
        var search = new MailVault.Core.Search.SearchService(repo);
        if (!string.IsNullOrWhiteSpace(text) && search.IndexComplete)
        {
            var filters = new MailVault.Core.Search.SearchFilters(From: MailVault.Core.Search.Period.Start(from), To: MailVault.Core.Search.Period.LastDay(to), Sender: sender, Domain: domain,
                IncludeCold: true, Recipient: recipient);
            var page = search.SearchEmails(text, filters, MailVault.Core.Search.SearchSort.Newest, limit, offset);
            return new Page<EmailHit>(page.Total, page.Offset, page.Items.Select(h => new EmailHit(h.EmailId, h.ThreadId, h.Sent, h.From, h.Subject,
                Text.TextNormalizer.Truncate(h.Snippet.Replace('\n', ' ').Replace('\r', ' '), 200))).ToList());
        }
        var p = new DynamicParameters();
        var where = new List<string> { "e.purged=0" };
        var bodies = !string.IsNullOrWhiteSpace(text);
        if (bodies) { where.Add("(e.subject LIKE @t ESCAPE '!' OR e.body_delta LIKE @t ESCAPE '!')"); p.Add("t", SqlText.Contains(text!)); }
        if (!string.IsNullOrWhiteSpace(sender)) { where.Add("(e.sender_address LIKE @s ESCAPE '!' OR e.sender_name LIKE @s ESCAPE '!')"); p.Add("s", SqlText.Contains(sender.Trim().TrimStart('@'))); }
        if (!string.IsNullOrWhiteSpace(recipient))
        {
            where.Add("(e.to_list LIKE @r ESCAPE '!' OR e.cc_list LIKE @r ESCAPE '!' OR e.bcc_list LIKE @r ESCAPE '!')");
            p.Add("r", SqlText.Contains(recipient.Trim().TrimStart('@')));
        }
        if (!string.IsNullOrWhiteSpace(domain))
        {
            where.Add("(e.sender_address LIKE @d ESCAPE '!' OR e.to_list LIKE @d ESCAPE '!' OR e.cc_list LIKE @d ESCAPE '!')");
            p.Add("d", SqlText.Contains(domain.Trim().TrimStart('@')));
        }
        if (MailVault.Core.Search.Period.Start(from) is { } f) { where.Add("e.sent_utc >= @from"); p.Add("from", f); }
        if (MailVault.Core.Search.Period.LastDay(to) is { } tt) { where.Add("e.sent_utc < @to"); p.Add("to", tt.AddDays(1)); }
        var filter = "WHERE " + string.Join(" AND ", where);
        p.Add("limit", Math.Clamp(limit, 1, MaxPage));
        p.Add("offset", Math.Max(0, offset));
        var table = bodies ? "emails e" : "emails e INDEXED BY ix_emails_people";
        using var c = repo.Db.Open();
        var total = c.ExecuteScalar<int>($"SELECT COUNT(*) FROM {table} {filter}", p);
        // Page ids from the index, then the page's rows (one body prefix each).
        var ids = c.Query<long>($"SELECT e.id FROM {table} {filter} ORDER BY e.sent_utc DESC, e.id DESC LIMIT @limit OFFSET @offset", p).ToList();
        var hits = ids.Count == 0 ? [] : c.Query<EmailRecord>("""
            SELECT e.id, e.thread_id, e.sent_utc, e.sender_name, e.sender_address, e.subject, substr(e.body_delta,1,300) AS body_delta
            FROM emails e WHERE e.id IN @ids ORDER BY e.sent_utc DESC, e.id DESC
            """, new { ids }).Select(e => new EmailHit(e.Id, e.ThreadId, e.SentUtc, e.SenderAddress ?? e.SenderName ?? "?", e.Subject,
                Text.TextNormalizer.Truncate((e.BodyDelta ?? "").Replace('\n', ' ').Replace('\r', ' '), 200))).ToList();
        return new Page<EmailHit>(total, Math.Max(0, offset), hits);
    }

    public IReadOnlyList<Repository.AuditEntry> AuditLog(int limit = 100) => repo.GetAuditLog(Math.Clamp(limit, 1, 1000));

    public object Settings() => new
    {
        Workspace = workspace.Root,
        Threshold = new AnalysisService(repo).Threshold,
        PromptVersion = AnalysisPrompt.EffectiveVersion(AnalysisRubric.Load(repo)),
        RetentionRules = Analysis.RetentionRules.List(repo),
        PartyLeadDays = ProjectRule.LeadDays,
        PartyTailDays = ProjectRule.TailDays,
        Settings = Setup.WorkspaceSettings.GetAll(repo),
    };

    // ================================================================================== rules & tagging
    public object GetRules()
    {
        var r = repo.LoadRules();
        return new
        {
            Internal = r.InternalDomains.Select(x => x.Domain),
            Clients = r.ClientDomains.Select(x => new { x.Domain, x.ClientName }),
            Neutral = r.Neutral.Select(x => new { x.Pattern, x.Note }),
            Projects = r.Projects.Select(ToView),
            InternalTopics = r.InternalTopics.Select(x => new { x.Topic, x.Keywords, x.FolderKeywords }),
        };
    }

    public IReadOnlyList<DiscoveredParticipant> ListDomains(int minEmails = 2, string? tag = null, string? search = null, int limit = 100)
    {
        var rules = repo.LoadRules();
        ParticipantTag? want = string.IsNullOrWhiteSpace(tag) ? null : ParseTag(tag);
        return DomainDiscovery.Discover(repo, rules, Math.Max(1, minEmails))
            .Where(d => want is null || d.CurrentTag == want)
            .Where(d => string.IsNullOrWhiteSpace(search) || d.Key.Contains(search, StringComparison.OrdinalIgnoreCase)
                        || d.DisplayNames.Contains(search, StringComparison.OrdinalIgnoreCase)
                        || d.SampleSubjects.Contains(search, StringComparison.OrdinalIgnoreCase))
            .Take(Math.Clamp(limit, 1, 1000))
            .ToList();
    }

    /// <summary>Tags domains/addresses in one batch. Returns what changed; the threads change group at the next reclassification.</summary>
    public object TagParticipants(IReadOnlyList<TagItem> items)
    {
        if (items.Count == 0) throw new ArgumentException("No items.");
        var rules = repo.LoadRules();
        foreach (var i in items)
        {
            if (string.IsNullOrWhiteSpace(i.Key)) throw new ArgumentException("Every item needs a key (domain or address).");
            var tag = ParseTag(i.Tag);
            if (tag == ParticipantTag.Client && string.IsNullOrWhiteSpace(i.ClientName))
                throw new ArgumentException($"{i.Key}: CLIENT needs client_name.");
            DomainDiscovery.ApplyTag(rules, i.Key, tag, tag == ParticipantTag.ProjectParty ? i.ClientName : i.ClientName, i.Project, i.Role);
        }
        repo.SaveRules(rules);
        return new { Tagged = items.Count, Next = "Run start_reclassify to apply the new tags to the threads." };
    }

    public IReadOnlyList<ProjectView> ListProjects()
    {
        var rules = repo.LoadRules();
        using var c = repo.Db.Open();
        var counts = c.Query<(string Name, int Threads, int Emails)>("""
            SELECT project_name, COUNT(*), COALESCE(SUM(email_count),0) FROM threads WHERE project_name IS NOT NULL GROUP BY project_name
            """).ToDictionary(x => x.Name, StringComparer.OrdinalIgnoreCase);
        return rules.Projects.Select(p => ToView(p) with
        {
            Threads = counts.TryGetValue(p.ProjectName, out var n) ? n.Threads : 0,
            Emails = counts.TryGetValue(p.ProjectName, out var m) ? m.Emails : 0,
        }).ToList();
    }

    /// <summary>Creates or updates a project by name (case-insensitive). Omitted fields keep their value.</summary>
    public ProjectView UpsertProject(ProjectInput input)
    {
        if (string.IsNullOrWhiteSpace(input.Name)) throw new ArgumentException("name is required.");
        var rules = repo.LoadRules();
        var p = FindProject(rules, input.Name);
        if (p is null) { p = new ProjectRule { ProjectName = input.Name.Trim() }; rules.Projects.Add(p); }
        if (input.Kind is not null) p.Kind = Repository.ParseKind(input.Kind) ?? throw new ArgumentException("kind must be recurring, oneoff or internal.");
        if (input.Client is not null) p.ClientName = input.Client.Trim().Length == 0 ? null : input.Client.Trim();
        if (input.Keywords is not null) p.Pattern = input.Keywords.Trim();
        if (input.IsRegex is { } rx) p.IsRegex = rx;
        if (p.IsRegex && p.Pattern.Length > 0)
        {
            try { _ = new Regex(p.Pattern, RegexOptions.None, TimeSpan.FromMilliseconds(250)); }
            catch (ArgumentException ex) { throw new ArgumentException("Invalid regex: " + ex.Message); }
        }
        if (input.Start is not null) p.StartUtc = input.Start.Length == 0 ? null : MailVault.Core.Search.Period.Start(input.Start);
        if (input.End is not null) p.EndUtc = input.End.Length == 0 ? null : MailVault.Core.Search.Period.Start(input.End);
        if (input.Note is not null) p.Note = input.Note.Length == 0 ? null : input.Note;
        if (p.EffectiveKind == ProjectKind.Recurring && string.IsNullOrWhiteSpace(p.ClientName))
            throw new ArgumentException("A recurring project needs its client.");
        if (p.StartUtc is { } s && p.EndUtc is { } e && e < s) throw new ArgumentException("end is before start.");
        repo.SaveRules(rules);
        return ToView(FindProject(repo.LoadRules(), p.ProjectName)!);
    }

    public bool RemoveProject(string name)
    {
        var rules = repo.LoadRules();
        var n = rules.Projects.RemoveAll(p => string.Equals(p.ProjectName.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase));
        if (n > 0) repo.SaveRules(rules);
        return n > 0;
    }

    public ProjectView SetProjectParties(string project, IReadOnlyList<PartyInput>? add, IReadOnlyList<string>? remove)
    {
        var rules = repo.LoadRules();
        var p = FindProject(rules, project) ?? throw new ArgumentException($"Project '{project}' not found.");
        foreach (var r in remove ?? []) p.Parties.RemoveAll(x => string.Equals(x.Pattern.Trim(), r.Trim(), StringComparison.OrdinalIgnoreCase));
        foreach (var a in add ?? [])
        {
            if (string.IsNullOrWhiteSpace(a.Pattern)) continue;
            p.Parties.RemoveAll(x => string.Equals(x.Pattern.Trim(), a.Pattern.Trim(), StringComparison.OrdinalIgnoreCase));
            p.Parties.Add(new ProjectParty { Pattern = a.Pattern.Trim().ToLowerInvariant(), Role = PartyRoles.Normalize(a.Role), Name = a.Name });
        }
        repo.SaveRules(rules);
        return ToView(FindProject(repo.LoadRules(), project)!);
    }

    public object SetInternalTopic(string topic, string? keywords, string? folderKeywords)
    {
        if (string.IsNullOrWhiteSpace(topic)) throw new ArgumentException("topic is required.");
        var rules = repo.LoadRules();
        var t = rules.InternalTopics.FirstOrDefault(x => string.Equals(x.Topic.Trim(), topic.Trim(), StringComparison.OrdinalIgnoreCase));
        if (t is null) { t = new InternalTopicRule { Topic = topic.Trim() }; rules.InternalTopics.Add(t); }
        if (keywords is not null) t.Keywords = keywords;
        if (folderKeywords is not null) t.FolderKeywords = folderKeywords;
        repo.SaveRules(rules);
        return new { t.Topic, t.Keywords, t.FolderKeywords };
    }

    public bool RemoveInternalTopic(string topic)
    {
        var rules = repo.LoadRules();
        var n = rules.InternalTopics.RemoveAll(x => string.Equals(x.Topic.Trim(), topic.Trim(), StringComparison.OrdinalIgnoreCase));
        if (n > 0) repo.SaveRules(rules);
        return n > 0;
    }

    /// <summary>
    /// Candidate one-off engagements: external domains/addresses with no tag, grouped into bursts of activity (threads
    /// less than <paramref name="gapDays"/> apart), with recurring code names in subjects ("Project X", "DD …", "M&amp;A …").
    /// </summary>
    public IReadOnlyList<ProjectSuggestion> SuggestProjects(int minThreads = 3, int gapDays = 90, int limit = 20)
    {
        var rules = repo.LoadRules();
        var perKey = new Dictionary<string, Dictionary<long, (DateTime? First, DateTime? Last, string Subject, int Emails, HashSet<string> Others)>>(StringComparer.OrdinalIgnoreCase);
        using (var c = repo.Db.Open())
        {
            foreach (var e in c.Query<EmailRecord>("""
                SELECT id, thread_id, sender_address, to_list, cc_list, bcc_list, subject, sent_utc FROM emails
                WHERE purged=0 AND thread_id IS NOT NULL
                """, buffered: false))
            {
                var keys = e.ParticipantAddresses().Select(KeyOf).OfType<string>()
                    .Where(k => DomainDiscovery.CurrentTag(k, rules).Tag == ParticipantTag.None)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var k in keys)
                {
                    if (!perKey.TryGetValue(k, out var threads)) perKey[k] = threads = [];
                    var tid = e.ThreadId!.Value;
                    var cur = threads.TryGetValue(tid, out var x) ? x : (null, null, e.Subject, 0, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                    cur.First = Min(cur.First, e.SentUtc);
                    cur.Last = Max(cur.Last, e.SentUtc);
                    cur.Emails++;
                    foreach (var o in keys) if (!string.Equals(o, k, StringComparison.OrdinalIgnoreCase)) cur.Others.Add(o);
                    threads[tid] = cur;
                }
            }
        }
        // A key present in a large share of all threads is the firm itself or a ubiquitous service, not an engagement party.
        var allThreads = perKey.Values.SelectMany(t => t.Keys).Distinct().Count();
        var result = new List<ProjectSuggestion>();
        foreach (var (key, threads) in perKey)
        {
            if (allThreads > 20 && threads.Count > allThreads * 0.25) continue;
            var ordered = threads.OrderBy(t => t.Value.First ?? DateTime.MaxValue).ToList();
            var burst = new List<KeyValuePair<long, (DateTime? First, DateTime? Last, string Subject, int Emails, HashSet<string> Others)>>();
            DateTime? burstLast = null;
            void Close()
            {
                if (burst.Count >= minThreads)
                {
                    var subjects = burst.Select(b => b.Value.Subject).ToList();
                    result.Add(new ProjectSuggestion(key,
                        $"{burst.Min(b => b.Value.First):yyyy-MM-dd} → {burst.Max(b => b.Value.Last):yyyy-MM-dd}",
                        burst.Count, burst.Sum(b => b.Value.Emails), CodeNames(subjects),
                        subjects.Distinct().Take(8).ToList(), burst.Select(b => b.Key).Take(10).ToList(),
                        burst.SelectMany(b => b.Value.Others).GroupBy(o => o, StringComparer.OrdinalIgnoreCase)
                            .OrderByDescending(g => g.Count()).Take(6).Select(g => g.Key).ToList()));
                }
                burst.Clear();
            }
            foreach (var t in ordered)
            {
                if (burstLast is { } bl && t.Value.First is { } f && (f - bl).TotalDays > gapDays) Close();
                burst.Add(t);
                burstLast = Max(burstLast, t.Value.Last);
            }
            Close();
        }
        return result.OrderByDescending(s => s.CodeNames.Count > 0).ThenByDescending(s => s.Threads).Take(Math.Clamp(limit, 1, 200)).ToList();

        static string? KeyOf(string address)
        {
            var d = AddressParser.Domain(address);
            return d is null ? null : DomainDiscovery.PublicDomains.Contains(d) ? address.ToLowerInvariant() : d.ToLowerInvariant();
        }
        static DateTime? Min(DateTime? a, DateTime? b) => a is null ? b : b is null ? a : a < b ? a : b;
        static DateTime? Max(DateTime? a, DateTime? b) => a is null ? b : b is null ? a : a > b ? a : b;
    }

    private static readonly Regex CodeName = new(
        @"(?i)\b(?:project|dự án|du an|dd|due diligence|m&a|deal)\s*[:\-–]?\s*(?<name>[\p{Lu}][\p{L}\p{N}&\-]{2,}(?:\s+[\p{Lu}][\p{L}\p{N}&\-]{2,})?)",
        RegexOptions.CultureInvariant);

    internal static IReadOnlyList<string> CodeNames(IEnumerable<string> subjects) =>
        subjects.SelectMany(s => CodeName.Matches(s).Select(m => m.Value.Trim()))
            .GroupBy(x => x, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count())
            .Take(5).Select(g => g.Key).ToList();

    // ================================================================================== classification
    public IReadOnlyList<ClassificationChange> PreviewClassification(IReadOnlyCollection<long> threadIds)
    {
        if (threadIds.Count == 0 || threadIds.Count > MaxPage) throw new ArgumentException($"Give 1–{MaxPage} thread ids (use start_reclassify with dry_run for all threads).");
        var rules = repo.LoadRules();
        var classifier = new ThreadClassifier(rules);
        var overrides = repo.GetClassificationOverrides();
        var list = new List<ClassificationChange>();
        using var c = repo.Db.Open();
        foreach (var id in threadIds)
        {
            var t = repo.GetThread(id, c);
            if (t is null) continue;
            var r = overrides.TryGetValue(id, out var o) ? Repository.ResolveOverride(rules, o) : classifier.Classify(IngestionPipeline.BuildInput(repo.GetThreadEmailsForClassification(id, c)));
            list.Add(new ClassificationChange(id, t.Subject, Describe(t), Describe(r), o is not null));
        }
        return list;
    }

    /// <summary>Classifies every thread with the current rules without writing; returns the moves (group → group counts and samples).</summary>
    public object ReclassifyDryRun(IProgress<PipelineProgress>? progress, CancellationToken ct)
    {
        var rules = repo.LoadRules();
        var classifier = new ThreadClassifier(rules);
        var overrides = repo.GetClassificationOverrides();
        var ids = repo.GetThreadIds();
        var moves = new Dictionary<string, int>();
        var samples = new List<ClassificationChange>();
        int n = 0, changed = 0;
        using var c = repo.Db.Open();
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            if (overrides.ContainsKey(id)) continue;
            var t = repo.GetThread(id, c)!;
            var r = classifier.Classify(IngestionPipeline.BuildInput(repo.GetThreadEmailsForClassification(id, c)));
            var before = Describe(t);
            var after = Describe(r);
            if (before != after)
            {
                changed++;
                var k = $"{t.Group.ToString().ToUpperInvariant()} → {r.Group.ToString().ToUpperInvariant()}";
                moves[k] = moves.GetValueOrDefault(k) + 1;
                if (samples.Count < 50) samples.Add(new ClassificationChange(id, t.Subject, before, after, false));
            }
            if (++n % 500 == 0) progress?.Report(new PipelineProgress("preview", "Đang xem trước phân nhóm…", n, ids.Count));
        }
        return new { Threads = ids.Count, Changed = changed, Moves = moves, Samples = samples };
    }

    public object SetThreadClassification(IReadOnlyCollection<long> threadIds, string group, string? client, string? project, string? topic, string? note)
    {
        if (threadIds.Count == 0) throw new ArgumentException("No thread ids.");
        var g = ParseGroupFilter(group) is { } x && x != ThreadGroup.Unclassified ? x : throw new ArgumentException("group must be CLIENT, PROJECT or INTERNAL.");
        var n = repo.SetThreadClassification(threadIds, g, client, project, topic, note);
        return new { Updated = n, Threads = PreviewClassification(threadIds.Take(MaxPage).ToList()) };
    }

    public object ClearThreadClassification(IReadOnlyCollection<long> threadIds)
    {
        if (threadIds.Count == 0) throw new ArgumentException("No thread ids.");
        var n = repo.ClearThreadClassification(threadIds);
        IngestionPipeline.ClassifyThreads(repo, threadIds, null, CancellationToken.None);
        return new { Cleared = n };
    }

    private static string Describe(ThreadRecord t) => Describe(new ClassificationResult(t.Group, t.ClientName, t.ProjectName, t.InternalTopic, t.ProjectKind));

    private static string Describe(ClassificationResult r) => r.Group switch
    {
        ThreadGroup.Client => $"CLIENT/{r.ClientName}/{r.ProjectName ?? ThreadRecord.GeneralFolder}",
        ThreadGroup.Project => r.ProjectKind == ProjectKind.OneOff && r.ClientName is not null
            ? $"PROJECT/{r.ProjectName} (KH: {r.ClientName})" : $"PROJECT/{r.ProjectName}",
        ThreadGroup.Internal => $"INTERNAL/{r.InternalTopic ?? ThreadClassifier.DefaultInternalTopic}",
        _ => "UNCLASSIFIED",
    };

    // ================================================================================== analysis & review
    /// <summary>Re-analyses whole threads (e.g. after a rubric change): the summary is dropped and every email is sent again.</summary>
    public object ReanalyzeThreads(IReadOnlyCollection<long> threadIds)
    {
        if (threadIds.Count == 0) throw new ArgumentException("No thread ids.");
        var n = SqliteBusy.Retry(() =>
        {
            using var c = repo.Db.Open();
            using var tx = c.BeginTransaction();
            var k = c.Execute("""
                UPDATE threads SET analysis_status=0, problem_context=NULL, professional_exchange_json=NULL, analysis_error=NULL
                WHERE id=@id AND analysis_status<>1
                """, threadIds.Select(id => new { id }), tx);
            // old AI scores keep deciding until replaced, but no longer count as assessed: a thread longer than one part
            // (AnalysisService.MaxEmailsPerPart) is then re-scored in full, not just its first part
            c.Execute("""
                UPDATE assessments SET source='stale'
                WHERE thread_id=@id AND source='ai' AND EXISTS (SELECT 1 FROM threads t WHERE t.id=@id AND t.analysis_status=0)
                """, threadIds.Select(id => new { id }), tx);
            Repository.Audit(c, tx, "analysis.reanalyze", "threads", string.Join(",", threadIds.Take(50)), $"{k} thread(s)");
            tx.Commit();
            return k;
        });
        return new { Requeued = n, Note = "Earlier scores stay until the new analysis overwrites them; manual KEEP/DELETE decisions are kept." };
    }

    public object SetThreshold(int threshold)
    {
        repo.SetThreshold(threshold);
        var s = repo.GetStats();
        return new { Threshold = threshold, s.Keep, s.Delete };
    }

    /// <summary>Sets KEEP / DELETE (or AI = remove the manual decision) on emails and/or whole threads.</summary>
    public object SetDisposition(IReadOnlyCollection<long>? emailIds, IReadOnlyCollection<long>? threadIds, string disposition, string? reason) =>
        SetDisposition(DispositionTargets(emailIds, threadIds), ParseDisposition(disposition), reason);

    private object SetDisposition(IReadOnlyCollection<long> ids, Disposition? d, string? reason)
    {
        var (updated, notAssessed) = repo.SetOverrides(ids, d, reason);
        return new { Updated = updated, NotAnalysedYet = notAssessed };
    }

    private static Disposition? ParseDisposition(string? disposition) => disposition?.Trim().ToUpperInvariant() switch
    {
        "KEEP" => Disposition.Keep,
        "DELETE" => Disposition.Delete,
        "AI" or "CLEAR" or "AUTO" => null,
        _ => throw new ArgumentException("disposition must be KEEP, DELETE or AI."),
    };

    /// <summary>The emails meant: those given plus every analysed email of the threads given.</summary>
    private HashSet<long> DispositionTargets(IReadOnlyCollection<long>? emailIds, IReadOnlyCollection<long>? threadIds)
    {
        var ids = new HashSet<long>(emailIds ?? []);
        using (var c = repo.Db.Open())
            foreach (var t in threadIds ?? [])
                ids.UnionWith(c.Query<long>("SELECT email_id FROM assessments WHERE thread_id=@t", new { t }));
        if (ids.Count == 0) throw new ArgumentException("No emails: give emailIds or threadIds of analysed threads.");
        return ids;
    }

    // ================================================================================== purge
    /// <summary>
    /// Two-phase purge. Without <paramref name="confirmToken"/>: preview (counts, bytes) and a token bound to the exact set of
    /// emails shown. With it: purges at most that set — DELETE decisions, rules or threshold changes made after the preview
    /// never widen it, and each email is re-checked against legal holds inside the purge transaction.
    /// </summary>
    public PurgePreview Purge(string? confirmToken)
    {
        if (!string.IsNullOrWhiteSpace(confirmToken))
        {
            var approved = (IReadOnlyCollection<long>)Confirmations.Redeem(confirmToken, "purge_deleted", new { op = "purge" })!;
            using var lck = WorkspaceLock.Acquire(workspace, "mcp: purge");
            var r = new ExportService(repo, workspace).PurgeDeleted(approved);
            return new PurgePreview(r.Purged, 0, 0, true, LatestPurgeBackup(), repo.CountHeldDeletedEmails(), Failed: r.Failed);
        }
        var items = repo.GetDeletedEmails();
        long bytes = 0;
        foreach (var (_, path) in items)
            if (path is not null && new FileInfo(workspace.Resolve(path)) is { Exists: true } fi) bytes += fi.Length;
        int blocked;
        using (var c = repo.Db.Open())
            blocked = c.ExecuteScalar<int>($"""
                SELECT COUNT(*) {Repository.PurgeFrom}
                WHERE e.purged=0 AND {SqlText.FinalA}=1
                  AND NOT (a.override_disposition=1 OR t.analysis_status=2)
                """);
        var held = repo.CountHeldDeletedEmails();
        if (items.Count == 0) return new PurgePreview(0, 0, blocked, false, null, held);
        if (!Setup.WorkspaceSettings.GetBool(repo, Setup.WorkspaceSettings.PurgeEnabled))
            throw new InvalidOperationException("Purge is disabled by the retention policy (retention.purge_enabled=false).");
        var token = Confirmations.Issue("purge_deleted", new { op = "purge" }, state: items.Select(i => i.Id).ToArray());
        return new PurgePreview(items.Count, bytes, blocked, false, null, held, token, (int)Setup.ConfirmTokens.DefaultLifetime.TotalMinutes);
    }

    private string? LatestPurgeBackup()
    {
        var folder = Path.Combine(workspace.Root, StateDatabase.BackupFolder);
        return Directory.Exists(folder)
            ? new DirectoryInfo(folder).GetFiles("*before-purge*.db").OrderByDescending(f => f.CreationTimeUtc).FirstOrDefault()?.FullName
            : null;
    }

    // ================================================================================== jobs
    /// <summary>
    /// Scans <paramref name="paths"/> (files, or folders searched with their sub-folders) or, when none are given, the
    /// workspace's source list (<see cref="Sources.SourceList"/>), falling back to <paramref name="sourceFolder"/>.
    /// </summary>
    public JobInfo StartScan(JobManager jobs, IMailSourceFactory factory, string? sourceFolder, IReadOnlyList<string>? paths, string? exclude)
    {
        IEnumerable<string> candidates = paths is { Count: > 0 }
            ? paths.Select(p => AgentPath(p, output: false)).ToList().SelectMany(p => Directory.Exists(p) ? Sources.SourceList.FilesOf(p) : [p])
            : Sources.SourceList.Load(repo).Count > 0
                ? Sources.SourceList.FilesToScan(Sources.SourceList.Load(repo))
                : string.IsNullOrWhiteSpace(sourceFolder) ? [] : Sources.SourceList.FilesOf(sourceFolder);
        var files = candidates
            .Where(f => string.IsNullOrWhiteSpace(exclude) || !Path.GetFileName(f).Contains(exclude, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var missing = files.Where(f => !File.Exists(f)).ToList();
        if (missing.Count > 0) throw new ArgumentException("Not found: " + string.Join(", ", missing));
        if (files.Count == 0) throw new ArgumentException("No .pst, .ost or .mbox files to scan: add files or folders to the source list (desktop app, Import data) or pass paths.");
        return jobs.Start("scan", (progress, ct) =>
        {
            var p = new IngestionPipeline(repo, workspace, factory);
            p.IngestAsync(files, progress, null, ct).GetAwaiter().GetResult();
            p.BuildThreads(progress);
            p.Classify(progress, ct);
            return new { Files = files.Count, Stats = repo.GetStats(), Sources = repo.GetSources().Select(s => new { s.Path, s.Status, s.ErrorItems, s.LastError }) };
        });
    }

    public JobInfo StartReclassify(JobManager jobs, bool dryRun) => jobs.Start(dryRun ? "reclassify-preview" : "reclassify", (progress, ct) =>
    {
        if (dryRun) return ReclassifyDryRun(progress, ct);
        var p = new IngestionPipeline(repo, workspace, NoSources.Instance);
        p.BuildThreads(progress);
        p.Classify(progress, ct);
        var s = repo.GetStats();
        return new { s.Threads, s.Client, s.Project, s.Internal, s.ThreadsNeedingUpdate };
    });

    public JobInfo StartVerify(JobManager jobs, IMailSourceFactory factory, bool live, bool files) => jobs.Start("verify", (progress, ct) =>
    {
        var report = new IntegrityService(repo, workspace, factory).Run(new IntegrityOptions(files, live), progress, ct);
        var path = Path.Combine(workspace.OutputRoot, $"Reconciliation_Report_{DateTime.Now:yyyyMMdd_HHmm}.xlsx");
        IntegrityService.WriteWorkbook(report, path);
        return new
        {
            report.IsClean, Report = path,
            Checks = report.Checks.Where(c => c.Count > 0).Select(c => new { c.Code, Severity = c.Severity.ToString(), c.Count, c.Description }),
            Findings = report.Findings.Take(50),
        };
    });

    public JobInfo StartExport(JobManager jobs, string? outputFolder, bool includePending, bool extractAttachments, string? scope = null)
    {
        var branches = ExportScopeItem.ParseList(scope);
        var root = AgentOutput(outputFolder, workspace.OutputRoot, folder: true);
        return jobs.Start("export", (progress, ct) =>
            new ExportService(repo, workspace).Export(new ExportOptions(root, extractAttachments, includePending, branches), progress, ct));
    }

    public JobInfo StartExportPst(JobManager jobs, string? path, bool includePending)
    {
        var target = AgentOutput(path, Path.Combine(workspace.OutputRoot, $"MailVault_Keep_{DateTime.Now:yyyyMMdd_HHmm}.pst"), folder: false);
        return jobs.Start("export-pst", (progress, ct) =>
            new PstExportService(repo, workspace).Export(new PstExportOptions(target, includePending), progress, ct));
    }

    /// <summary>Background job: KEEP emails as mbox files (one per client / project / topic) in an empty folder.</summary>
    public JobInfo StartExportMbox(JobManager jobs, string? folder, bool includePending)
    {
        var target = AgentOutput(folder, Path.Combine(workspace.OutputRoot, $"MailVault_Keep_{DateTime.Now:yyyyMMdd_HHmm}_mbox"), folder: true);
        return jobs.Start("export-mbox", (progress, ct) =>
            new MboxExportService(repo, workspace).Export(new MboxExportOptions(target, includePending), progress, ct));
    }

    private sealed class NoSources : IMailSourceFactory
    {
        public static readonly NoSources Instance = new();
        public bool CanOpen(string path) => false;
        public IMailSource Open(string path) => throw new NotSupportedException();
    }

    /// <summary>
    /// Where an agent may write an export. Inside the workspace Output folder anything goes; elsewhere the target must be a
    /// new file or a new/empty folder (an export never overwrites or mixes with the user's files) and never a system,
    /// profile-startup or program folder — the path comes from an AI that may have read it in an email. All of it holds for
    /// the folder the path really leads to, too: a junction must not carry an export into a folder refused by name.
    /// </summary>
    internal string AgentOutput(string? requested, string fallback, bool folder)
    {
        var target = string.IsNullOrWhiteSpace(requested) ? fallback : AgentPath(requested, output: true);
        WorkspaceGuard.EnsureOutsideSources(target, Sources.SourceList.ProtectedRoots(repo));
        var real = WorkspaceGuard.RealPath(target);
        if (WorkspaceGuard.IsInside(target, workspace.OutputRoot) && WorkspaceGuard.IsInside(real, WorkspaceGuard.RealPath(workspace.OutputRoot))) return target;
        if (!string.Equals(real, target, StringComparison.OrdinalIgnoreCase)) AgentPath(real, output: true);   // e.g. a link to a network share
        // the temporary folder lies inside a forbidden one (local application data) and is allowed
        static bool Under(string path, string root, string temp) =>
            WorkspaceGuard.IsInside(path, root) && !(WorkspaceGuard.IsInside(temp, root) && WorkspaceGuard.IsInside(path, temp));
        foreach (var root in ForbiddenOutputRoots())
            if (Under(target, root, Path.GetTempPath()) || Under(real, WorkspaceGuard.RealPath(root), WorkspaceGuard.RealPath(Path.GetTempPath())))
                throw new ArgumentException($"Exports cannot be written under {root}. Use the workspace Output folder or a folder of your own.");
        if (folder ? Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any() : File.Exists(target) || Directory.Exists(target))
            throw new ArgumentException($"'{target}' already exists{(folder ? " and is not empty" : "")}: give a new {(folder ? "or empty folder" : "file name")} (exports never overwrite).");
        return target;
    }

    /// <summary>
    /// Checks a path an agent passes, before anything touches it: only a drive path (X:\…) is accepted. Merely opening a
    /// network path (\\host\share, also written //host, \\?\UNC\…) connects to that host with the user's Windows credentials,
    /// and the path may come from an email. Drives the user mapped can be read, but nothing is exported to them. The workspace
    /// Output folder and the listed sources are the user's own choice and stay usable wherever they are. The desktop app and
    /// the CLI, where the user types the path, do not go through here.
    /// </summary>
    internal string AgentPath(string requested, bool output)
    {
        var full = Path.GetFullPath(requested.Trim());
        if (WorkspaceGuard.IsInside(full, workspace.OutputRoot)) return full;
        if (!output && Sources.SourceList.AllPaths(repo).Any(s => WorkspaceGuard.IsInside(full, s))) return full;
        var onDrive = full.Length >= 3 && char.IsAsciiLetter(full[0]) && full[1] == ':' && full[2] == Path.DirectorySeparatorChar
                      && full.IndexOf(':', 2) < 0;
        if (!onDrive)
            throw new ArgumentException($"'{requested}' is not a plain path on a drive (like D:\\Folder). Network and device paths are not accepted from an AI tool: "
                + "the user can open them in the desktop app or with the command line.");
        if (output && DriveTypeOf(full[..3]) == DriveType.Network)
            throw new ArgumentException($"'{requested}' is on a network drive. An AI tool can only export to a local drive; "
                + "export to the workspace Output folder and let the user copy it, or use the desktop app.");
        return full;
    }

    /// <summary>Replaced in tests; asks Windows about the drive letter, without contacting the server behind it.</summary>
    internal Func<string, DriveType> DriveTypeOf { get; set; } = root => new DriveInfo(root).DriveType;

    private static IEnumerable<string> ForbiddenOutputRoots() => new[]
        {
            Environment.SpecialFolder.Windows, Environment.SpecialFolder.System, Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolder.CommonApplicationData, Environment.SpecialFolder.Startup, Environment.SpecialFolder.CommonStartup,
        }
        .Select(Environment.GetFolderPath).Where(p => p.Length > 0);

    // ================================================================================== helpers
    private static ProjectRule? FindProject(RuleSet rules, string name) =>
        rules.Projects.FirstOrDefault(p => string.Equals(p.ProjectName.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase));

    private static ProjectView ToView(ProjectRule p) => new(p.ProjectName, Repository.KindText(p.EffectiveKind), p.ClientName, p.Pattern,
        p.IsRegex, p.StartUtc?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), p.EndUtc?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        p.Note, p.Parties.Select(x => new PartyInput(x.Pattern, x.Role, x.Name)).ToList(), 0, 0);

    public static ParticipantTag ParseTag(string? tag) => tag?.Trim().ToUpperInvariant().Replace("-", "_") switch
    {
        "CLIENT" => ParticipantTag.Client,
        "INTERNAL" => ParticipantTag.Internal,
        "NEUTRAL" => ParticipantTag.Neutral,
        "PROJECT_PARTY" or "PARTY" => ParticipantTag.ProjectParty,
        "NONE" or "" or null => ParticipantTag.None,
        _ => throw new ArgumentException("tag must be CLIENT, INTERNAL, NEUTRAL, PROJECT_PARTY or NONE."),
    };

    private static ThreadGroup? ParseGroupFilter(string? g) => g?.Trim().ToUpperInvariant() switch
    {
        null or "" or "ALL" => null,
        "CLIENT" => ThreadGroup.Client,
        "PROJECT" => ThreadGroup.Project,
        "INTERNAL" => ThreadGroup.Internal,
        "UNCLASSIFIED" => ThreadGroup.Unclassified,
        _ => throw new ArgumentException("group must be CLIENT, PROJECT, INTERNAL or UNCLASSIFIED."),
    };

}
