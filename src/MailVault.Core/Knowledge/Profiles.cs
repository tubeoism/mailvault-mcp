using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using MailVault.Core.Data;
using MailVault.Core.Search;
using MailVault.Core.Text;

namespace MailVault.Core.Knowledge;

public enum ProfileKind { Client, Project, ServiceLine }

public enum ProfileStatus { Missing, Current, Stale }

public sealed record ProfileCandidate(string Kind, string Name, int Threads, int WithInsight, DateTime? Last, ProfileStatus Status, int? Version, string? GeneratedUtc);

public sealed record ProfileSection(string Key, string Title, string Markdown);

public sealed record Profile(string Kind, string Name, ProfileStatus Status, int Version, string GeneratedUtc, string? Model,
    int ScopeThreads, IReadOnlyList<ProfileSection> Sections);

public sealed record Contact(string Address, string? Name, int Emails, bool Internal);

public sealed record TimelineThread(string Citation, long ThreadId, DateTime? First, DateTime? Last, string Subject, string? Issue,
    string? Outcome, long Emails);

public sealed record ScopeStats(long Threads, long Emails, DateTime? First, DateTime? Last, long Analysed, long WithInsight);

/// <summary>Everything the AI needs to write (or update) one profile, assembled from the database.</summary>
public sealed record ProfileBrief(string Kind, string Name, ScopeStats Scope, IReadOnlyList<Contact> Contacts,
    IReadOnlyList<(string Name, int Threads)> ServiceLines, IReadOnlyList<(string Topic, int Threads)> Topics,
    IReadOnlyList<TimelineThread> Timeline, IReadOnlyList<FactView> Facts, Profile? Previous, string Instructions,
    IReadOnlyList<string> Warnings);

public sealed class ProfileValidationException(string message) : Exception(message);

/// <summary>
/// Profiles of a client, a project or a service line: a few standard sections the AI writes from the insights, facts and
/// threads in scope (gathered here, deterministically), with every statement citing [E&lt;id&gt;/T&lt;id&gt;]. Each save keeps the
/// previous version; a profile becomes stale when newer insights exist in its scope.
/// </summary>
public sealed partial class ProfileService(Repository repo)
{
    public static readonly IReadOnlyList<(string Key, string Title)> Sections =
    [
        ("overview", "Tổng quan / Overview"),
        ("timeline", "Dòng thời gian / Timeline"),
        ("contacts", "Đầu mối liên hệ / Contacts"),
        ("recurring_issues", "Vấn đề thường gặp / Recurring issues"),
        ("approaches", "Cách xử lý và lập trường đã dùng / Approaches and positions"),
        ("risks", "Rủi ro và điểm tranh chấp / Risks and disputes"),
        ("open_items", "Việc còn mở / Open items"),
    ];

    public const int MaxTimeline = 150, MaxFacts = 300;

    public static ProfileKind ParseKind(string? kind) => kind?.Trim().ToLowerInvariant().Replace("-", "_") switch
    {
        "client" or "khach_hang" => ProfileKind.Client,
        "project" or "du_an" => ProfileKind.Project,
        "service_line" or "serviceline" or "service" => ProfileKind.ServiceLine,
        _ => throw new ArgumentException("kind must be client, project or service_line."),
    };

    public static string KindText(ProfileKind k) => k switch { ProfileKind.Client => "client", ProfileKind.Project => "project", _ => "service_line" };

    /// <summary>SQL condition selecting the threads (alias t) of a profile scope; parameter @name.</summary>
    internal static string ScopeSql(ProfileKind k) => k switch
    {
        ProfileKind.Client => "t.client_name = @name COLLATE NOCASE",
        ProfileKind.Project => "t.project_name = @name COLLATE NOCASE",
        _ => "t.id IN (SELECT thread_id FROM thread_service_lines WHERE service_line = @name COLLATE NOCASE)",
    };

    public IReadOnlyList<ProfileCandidate> Candidates(string? kind = null)
    {
        using var perfScope = Diagnostics.Perf.Measure("ProfileService.Candidates");
        ProfileKind? only = string.IsNullOrWhiteSpace(kind) ? null : ParseKind(kind);
        var list = new List<ProfileCandidate>();
        using var c = repo.Db.Open();
        var profiles = c.Query<(string Kind, string Name, int Version, string Generated)>("SELECT kind, name, version, generated_utc FROM profiles")
            .ToDictionary(p => (p.Kind, p.Name.ToLowerInvariant()));
        void Add(ProfileKind k, string sql)
        {
            if (only is not null && only != k) return;
            foreach (var r in c.Query<(string Name, int Threads, int WithInsight, DateTime? Last, string? LatestInsight)>(sql))
            {
                profiles.TryGetValue((KindText(k), r.Name.ToLowerInvariant()), out var p);
                var status = p.Generated is null ? ProfileStatus.Missing
                    : string.CompareOrdinal(r.LatestInsight ?? "", p.Generated) > 0 ? ProfileStatus.Stale : ProfileStatus.Current;
                list.Add(new ProfileCandidate(KindText(k), r.Name, r.Threads, r.WithInsight, r.Last, status, p.Generated is null ? null : p.Version, p.Generated));
            }
        }
        const string insights = "thread_insights i INDEXED BY ix_insights_version";   // the date comes after the long texts of the row
        const string agg = "COUNT(*), COUNT(i.thread_id), MAX(t.last_sent_utc), MAX(i.insight_utc)";
        Add(ProfileKind.Client, $"SELECT t.client_name, {agg} FROM threads t LEFT JOIN {insights} ON i.thread_id=t.id WHERE t.client_name IS NOT NULL AND t.client_name <> '' GROUP BY t.client_name COLLATE NOCASE ORDER BY 2 DESC");
        Add(ProfileKind.Project, $"SELECT t.project_name, {agg} FROM threads t LEFT JOIN {insights} ON i.thread_id=t.id WHERE t.project_name IS NOT NULL AND t.project_name <> '' GROUP BY t.project_name COLLATE NOCASE ORDER BY 2 DESC");
        Add(ProfileKind.ServiceLine, $"""
            SELECT s.name, COUNT(t.id), COUNT(i.thread_id), MAX(t.last_sent_utc), MAX(i.insight_utc)
            FROM service_lines s LEFT JOIN (SELECT DISTINCT thread_id, service_line FROM thread_service_lines) x ON x.service_line = s.name COLLATE NOCASE
            LEFT JOIN threads t ON t.id = x.thread_id LEFT JOIN {insights} ON i.thread_id = t.id
            GROUP BY s.name ORDER BY 2 DESC
            """);
        return list;
    }

    public ProfileBrief Brief(string kind, string name)
    {
        var k = ParseKind(kind);
        name = (name ?? "").Trim();
        var scope = ScopeSql(k);
        using var c = repo.Db.Open();
        var stats = c.QuerySingle<Rows.ScopeRow>($"""
            SELECT COUNT(*) AS threads, COALESCE(SUM(t.email_count), 0) AS emails, MIN(t.first_sent_utc) AS first, MAX(t.last_sent_utc) AS last,
                   SUM(CASE WHEN t.analysis_status = 2 THEN 1 ELSE 0 END) AS analysed,
                   (SELECT COUNT(*) FROM thread_insights i JOIN threads t ON t.id = i.thread_id WHERE {scope}) AS withinsight
            FROM threads t WHERE {scope}
            """, new { name }).ToRecord();
        if (stats.Threads == 0) throw new ArgumentException($"No threads for {KindText(k)} '{name}'. See list_profiles for the names.");
        var internalDomains = repo.LoadRules().InternalDomains.Select(d => d.Domain.Trim().TrimStart('@').ToLowerInvariant()).ToList();
        var contacts = c.Query<(string Address, string? Name, int Emails)>($"""
            SELECT LOWER(e.sender_address), MAX(e.sender_name), COUNT(*) FROM emails e JOIN threads t ON t.id = e.thread_id
            WHERE {scope} AND e.purged = 0 AND e.sender_address IS NOT NULL AND e.sender_address <> ''
            GROUP BY LOWER(e.sender_address) ORDER BY 3 DESC LIMIT 30
            """, new { name }).Select(x => new Contact(x.Address, x.Name, x.Emails,
                internalDomains.Any(d => x.Address.EndsWith("@" + d, StringComparison.Ordinal) || x.Address.EndsWith("." + d, StringComparison.Ordinal)))).ToList();
        var lines = c.Query<(string, int)>($"""
            SELECT x.service_line, COUNT(DISTINCT x.thread_id) FROM thread_service_lines x JOIN threads t ON t.id = x.thread_id
            WHERE {scope} GROUP BY x.service_line COLLATE NOCASE ORDER BY 2 DESC LIMIT 20
            """, new { name }).ToList();
        var topics = c.Query<(string, int)>($"""
            SELECT x.topic, COUNT(*) FROM thread_topics x JOIN threads t ON t.id = x.thread_id
            WHERE {scope} GROUP BY x.topic COLLATE NOCASE ORDER BY 2 DESC LIMIT 40
            """, new { name }).ToList();
        var timeline = c.Query<Rows.TimelineRow>($"""
            SELECT t.id AS threadid, t.first_sent_utc AS first, t.last_sent_utc AS last, t.subject,
                   COALESCE(i.issue, t.problem_context) AS issue, i.outcome, t.email_count AS emails
            FROM threads t LEFT JOIN thread_insights i ON i.thread_id = t.id
            WHERE {scope} AND (i.thread_id IS NOT NULL OR t.problem_context IS NOT NULL)
            ORDER BY t.last_sent_utc DESC LIMIT {MaxTimeline}
            """, new { name }).Select(r => r.ToRecord()).OrderBy(x => x.First).ToList();
        var facts = c.Query<Rows.FactRow>($"""
            SELECT {Rows.FactRow.Columns} FROM thread_facts f JOIN threads t ON t.id = f.thread_id WHERE {scope}
            ORDER BY COALESCE(f.fact_date, t.first_sent_utc) DESC LIMIT {MaxFacts}
            """, new { name }).Select(r => r.ToView()).OrderBy(f => f.Date ?? "").ToList();
        var warnings = new List<string>();
        var analysedWithoutInsight = stats.Analysed - stats.WithInsight;
        if (analysedWithoutInsight > 0)
            warnings.Add($"{analysedWithoutInsight} analysed thread(s) in scope have no insight yet: run claim_insights/submit_insights (client filter) first for a complete profile.");
        if (stats.Threads - stats.Analysed > 0)
            warnings.Add($"{stats.Threads - stats.Analysed} thread(s) in scope are not analysed yet (mailvault-curate).");
        if (timeline.Count >= MaxTimeline) warnings.Add($"Timeline limited to the {MaxTimeline} most recent threads.");
        var lang = Setup.WorkspaceSettings.Get(repo, Setup.WorkspaceSettings.Language);
        return new ProfileBrief(KindText(k), CanonicalName(c, k, name) ?? name, stats, contacts, lines, topics, timeline, facts,
            Get(KindText(k), name), Instructions(k, lang) + Environment.NewLine + UntrustedText.Notice, warnings);
    }

    private static string? CanonicalName(System.Data.IDbConnection c, ProfileKind k, string name) => k switch
    {
        ProfileKind.Client => c.QueryFirstOrDefault<string>("SELECT client_name FROM threads WHERE client_name = @name COLLATE NOCASE LIMIT 1", new { name }),
        ProfileKind.Project => c.QueryFirstOrDefault<string>("SELECT project_name FROM threads WHERE project_name = @name COLLATE NOCASE LIMIT 1", new { name }),
        _ => c.QueryFirstOrDefault<string>("SELECT name FROM service_lines WHERE name = @name COLLATE NOCASE", new { name }),
    };

    public static string Instructions(ProfileKind k, string language) => $"""
        Write the profile of this {KindText(k).Replace('_', ' ')} for colleagues of the firm, in {(language == "en" ? "English" : "Vietnamese")},
        as Markdown, from the data below only (Scope, Contacts, ServiceLines, Topics, Timeline, Facts; Previous = the last
        version, update it rather than starting over). Then call submit_profile with sections (key → Markdown):
        {string.Join("\n", Sections.Select(s => $"- {s.Key}: {s.Title}"))}
        Guidance: overview = who/what, relationship, scale, period, main service lines (5-8 sentences); timeline = the
        key events in date order; contacts = people by organisation and role (from the emails, do not invent roles);
        recurring_issues = the questions that come back, with how often; approaches = how the firm handled them, positions
        taken and legal bases — the reusable playbook; risks = disputes, complaints, sensitive points, fee issues;
        open_items = unresolved items and pending commitments with dates.
        Every statement of fact ends with its citation in square brackets: [E<email id>/T<thread id>] for a fact,
        [T<thread id>] for a thread. Cite only ids that appear in the data. Say plainly what the data does not show.
        Do not include personal remarks about individuals.
        """;

    [GeneratedRegex(@"\[(?:E(?<e>\d+)/)?T(?<t>\d+)\]|\[E(?<e2>\d+)\]")]
    private static partial Regex CitationRegex();

    private static long? EmailOf(Match m) =>
        m.Groups["e"].Success ? long.Parse(m.Groups["e"].Value, CultureInfo.InvariantCulture)
        : m.Groups["e2"].Success ? long.Parse(m.Groups["e2"].Value, CultureInfo.InvariantCulture) : null;

    /// <summary>Saves a new version of a profile after checking its sections and that every citation is in scope.</summary>
    public Profile Submit(string kind, string name, IReadOnlyDictionary<string, string> sections, string? model = null)
    {
        var k = ParseKind(kind);
        if (sections.Count == 0) throw new ProfileValidationException("No sections.");
        var unknown = sections.Keys.Where(key => Sections.All(s => s.Key != key)).ToList();
        if (unknown.Count > 0) throw new ProfileValidationException($"Unknown section(s): {string.Join(", ", unknown)}. Use: {string.Join(", ", Sections.Select(s => s.Key))}.");
        if (!sections.TryGetValue("overview", out var ov) || string.IsNullOrWhiteSpace(ov)) throw new ProfileValidationException("The overview section is required.");
        using var c = repo.Db.Open();
        var canonical = CanonicalName(c, k, name.Trim()) ?? throw new ProfileValidationException($"No {KindText(k)} named '{name}'.");
        var scope = ScopeSql(k);
        var threads = c.Query<long>($"SELECT t.id FROM threads t WHERE {scope}", new { name = canonical }).ToHashSet();
        // the thread of every email cited, in one read
        var cited = sections.Values.SelectMany(md => CitationRegex().Matches(md ?? "")).Select(EmailOf).OfType<long>().Distinct().ToList();
        var threadOf = cited.Chunk(500).SelectMany(ids => c.Query<(long Id, long? Thread)>("SELECT id, thread_id FROM emails WHERE id IN @ids", new { ids }))
            .ToDictionary(x => x.Id, x => x.Thread);
        var bad = new List<string>();
        foreach (var (key, md) in sections)
            foreach (Match m in CitationRegex().Matches(md ?? ""))
            {
                if (m.Groups["t"].Success && !threads.Contains(long.Parse(m.Groups["t"].Value, CultureInfo.InvariantCulture))) bad.Add(m.Value);
                else if (EmailOf(m) is { } e && (threadOf.GetValueOrDefault(e) is not { } tid || !threads.Contains(tid))) bad.Add(m.Value);
            }
        if (bad.Count > 0) throw new ProfileValidationException($"Citation(s) not in this {KindText(k).Replace('_', ' ')}'s scope: {string.Join(", ", bad.Distinct().Take(20))}.");

        using var tx = c.BeginTransaction();
        var now = DateTime.UtcNow;   // stored like insight_utc (same text format), so the two compare correctly
        var existing = c.QuerySingleOrDefault<(long Id, int Version, string Generated, string? Model)?>(
            "SELECT id, version, generated_utc, model FROM profiles WHERE kind=@kind AND LOWER(TRIM(name))=LOWER(@canonical)", new { kind = KindText(k), canonical }, tx);
        long id;
        int version;
        if (existing is { } ex)
        {
            var old = c.Query<(string Section, string Markdown)>("SELECT section, markdown FROM profile_sections WHERE profile_id=@Id ORDER BY ord", new { ex.Id }, tx)
                .ToDictionary(x => x.Section, x => x.Markdown);
            c.Execute("INSERT INTO profile_versions(profile_id, version, generated_utc, model, content_json) VALUES(@Id, @Version, @Generated, @Model, @json)",
                new { ex.Id, ex.Version, ex.Generated, ex.Model, json = JsonSerializer.Serialize(old) }, tx);
            id = ex.Id;
            version = ex.Version + 1;
            c.Execute("UPDATE profiles SET version=@version, generated_utc=@now, model=@model, scope_threads=@n WHERE id=@id",
                new { version, now, model, n = threads.Count, id }, tx);
            c.Execute("DELETE FROM profile_sections WHERE profile_id=@id", new { id }, tx);
        }
        else
        {
            version = 1;
            id = c.ExecuteScalar<long>("INSERT INTO profiles(kind, name, version, generated_utc, model, scope_threads) VALUES(@kind, @canonical, 1, @now, @model, @n) RETURNING id",
                new { kind = KindText(k), canonical, now, model, n = threads.Count }, tx);
        }
        for (int i = 0; i < Sections.Count; i++)
            if (sections.TryGetValue(Sections[i].Key, out var md) && !string.IsNullOrWhiteSpace(md))
                c.Execute("INSERT INTO profile_sections(profile_id, section, ord, markdown) VALUES(@id, @key, @i, @md)",
                    new { id, key = Sections[i].Key, i, md = md.Trim() }, tx);
        Repository.Audit(c, tx, "profile.save", KindText(k), canonical, $"version {version}");
        tx.Commit();
        return Get(KindText(k), canonical)!;
    }

    public Profile? Get(string kind, string name)
    {
        var k = ParseKind(kind);
        using var c = repo.Db.Open();
        var p = c.QuerySingleOrDefault<(long Id, string Name, int Version, string Generated, string? Model, int ScopeThreads)?>(
            "SELECT id, name, version, generated_utc, model, scope_threads FROM profiles WHERE kind=@kind AND LOWER(TRIM(name))=LOWER(TRIM(@name))",
            new { kind = KindText(k), name });
        if (p is not { } pr) return null;
        var latest = c.ExecuteScalar<string?>($"SELECT MAX(i.insight_utc) FROM thread_insights i JOIN threads t ON t.id=i.thread_id WHERE {ScopeSql(k)}", new { name = pr.Name });
        var status = string.CompareOrdinal(latest ?? "", pr.Generated) > 0 ? ProfileStatus.Stale : ProfileStatus.Current;
        var sections = c.Query<(string Section, string Markdown)>("SELECT section, markdown FROM profile_sections WHERE profile_id=@Id ORDER BY ord", new { pr.Id })
            .Select(s => new ProfileSection(s.Section, Sections.FirstOrDefault(x => x.Key == s.Section).Title ?? s.Section, s.Markdown)).ToList();
        return new Profile(KindText(k), pr.Name, status, pr.Version, pr.Generated, pr.Model, pr.ScopeThreads, sections);
    }

    public static string ToMarkdown(Profile p, string firm)
    {
        var sb = new StringBuilder();
        sb.Append("# ").Append(p.Kind switch { "client" => "Hồ sơ khách hàng", "project" => "Hồ sơ dự án", _ => "Hồ sơ mảng dịch vụ" })
          .Append(": ").AppendLine(p.Name);
        sb.AppendLine();
        sb.Append("> ").Append(string.IsNullOrWhiteSpace(firm) ? "" : firm + " · ")
          .Append($"phiên bản {p.Version} · cập nhật {p.GeneratedUtc[..Math.Min(10, p.GeneratedUtc.Length)]} · {p.ScopeThreads} luồng")
          .AppendLine(p.Status == ProfileStatus.Stale ? " · có dữ liệu mới chưa cập nhật" : "");
        sb.AppendLine("> Trích dẫn [E…/T…] là mã email/luồng trong Mail Vault (tra bằng get_email / get_thread).");
        foreach (var s in p.Sections)
        {
            sb.AppendLine();
            sb.Append("## ").AppendLine(s.Title);
            sb.AppendLine();
            sb.AppendLine(s.Markdown);
        }
        return sb.ToString();
    }

    private static bool IsPdf(string? format) => format?.Trim().ToLowerInvariant() switch
    {
        null or "" or "md" or "markdown" => false,
        "pdf" => true,
        _ => throw new ArgumentException("format must be md or pdf."),
    };

    private Profile Saved(string kind, string name) => Get(kind, name) ?? throw new ArgumentException($"No profile for {kind} '{name}' yet.");

    /// <summary>The file <see cref="Export"/> writes in <paramref name="folder"/>; nothing is written here.</summary>
    public string ExportPath(string kind, string name, string folder, string? format = null) => ExportPath(Saved(kind, name), folder, IsPdf(format));

    private static string ExportPath(Profile p, string folder, bool pdf)
    {
        var safe = new string(p.Name.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_').ToArray()).Trim('_');
        return Path.Combine(folder, $"{p.Kind}_{(safe.Length == 0 ? "profile" : safe)}_v{p.Version}.{(pdf ? "pdf" : "md")}");
    }

    /// <summary>
    /// Writes the saved profile under <paramref name="folder"/> as Markdown (<paramref name="format"/> md, default) or as a
    /// formatted PDF (pdf); returns the file path.
    /// </summary>
    public string Export(string kind, string name, string folder, string? format = null)
    {
        var pdf = IsPdf(format);
        var p = Saved(kind, name);
        WorkspaceGuard.EnsureOutsideSources(folder, Sources.SourceList.ProtectedRoots(repo));
        Directory.CreateDirectory(folder);
        var path = ExportPath(p, folder, pdf);
        var markdown = ToMarkdown(p, Setup.WorkspaceSettings.Get(repo, Setup.WorkspaceSettings.FirmName));
        if (pdf) MarkdownPdf.Write(markdown, path, p.Name);
        else File.WriteAllText(path, markdown, new UTF8Encoding(false));
        return path;
    }
}

public sealed record Precedent(string Citation, long ThreadId, string Subject, string? Client, string? Project, DateTime? First, DateTime? Last,
    string Issue, string? Approach, string? Outcome, IReadOnlyList<string> Topics, IReadOnlyList<FactView> KeyFacts);

public sealed record TimelineEntry(string? Date, string Kind, string Text, string? Actor, string Citation, string ThreadSubject);

/// <summary>Precedents (how similar matters were handled), timelines of facts and topic counts.</summary>
public sealed class KnowledgeQueries(Repository repo)
{
    /// <param name="byMeaning">Threads closest in meaning to the question (best first), fused with the keyword ranking when given.</param>
    public IReadOnlyList<Precedent> FindPrecedents(string question, string? client = null, string? serviceLine = null, int limit = 10,
        IReadOnlyList<long>? byMeaning = null)
    {
        limit = Math.Clamp(limit, 1, 30);
        string? q = null;
        try { q = SearchQuery.BuildAny(question); }
        catch (ArgumentException) when (byMeaning is { Count: > 0 }) { }
        var p = new DynamicParameters(new { q, limit = byMeaning is null ? limit : 100 });
        var where = "";
        if (!string.IsNullOrWhiteSpace(client)) { where += " AND t.client_name LIKE @client ESCAPE '!'"; p.Add("client", Data.SqlText.Contains(client)); }
        if (!string.IsNullOrWhiteSpace(serviceLine))
        {
            where += " AND t.id IN (SELECT thread_id FROM thread_service_lines WHERE service_line LIKE @line ESCAPE '!')";
            p.Add("line", Data.SqlText.Contains(serviceLine));
        }
        using var c = repo.Db.Open();
        var keyword = q is null ? [] : c.Query<long>($"""
            SELECT t.id FROM insight_fts JOIN thread_insights i ON i.thread_id = insight_fts.rowid JOIN threads t ON t.id = i.thread_id
            WHERE insight_fts MATCH @q {where}
            ORDER BY bm25(insight_fts, 4.0, 3.0, 1.0, 3.0, 1.0) LIMIT @limit
            """, p).ToList();
        var ids = keyword;
        if (byMeaning is { Count: > 0 })
        {
            p.Add("ids", byMeaning);
            var allowed = c.Query<long>($"SELECT t.id FROM threads t JOIN thread_insights i ON i.thread_id = t.id WHERE t.id IN @ids {where}", p).ToHashSet();
            var meaning = byMeaning.Where(allowed.Contains).ToList();
            var score = new Dictionary<long, double>();
            for (int i = 0; i < keyword.Count; i++) score[keyword[i]] = 1.0 / (60 + i + 1);
            for (int i = 0; i < meaning.Count; i++) score[meaning[i]] = score.GetValueOrDefault(meaning[i]) + 1.0 / (60 + i + 1);
            ids = score.OrderByDescending(x => x.Value).Select(x => x.Key).ToList();
        }
        ids = ids.Take(limit).ToList();
        var rows = c.Query<(long Id, string Subject, string? Client, string? Project, DateTime? First, DateTime? Last, string Issue, string? Approach, string? Outcome)>("""
            SELECT t.id, t.subject, t.client_name, t.project_name, t.first_sent_utc, t.last_sent_utc, i.issue, i.approach, i.outcome
            FROM threads t JOIN thread_insights i ON i.thread_id = t.id WHERE t.id IN @ids
            """, new { ids }).ToDictionary(r => r.Id);
        return ids.Where(rows.ContainsKey).Select(id => rows[id]).Select(r => new Precedent($"T{r.Id}", r.Id, r.Subject, r.Client, r.Project, r.First, r.Last, r.Issue, r.Approach, r.Outcome,
            c.Query<string>("SELECT topic FROM thread_topics WHERE thread_id=@Id", new { r.Id }).ToList(),
            c.Query<Rows.FactRow>($"""
                SELECT {Rows.FactRow.Columns} FROM thread_facts f
                WHERE f.thread_id=@Id AND f.kind IN ('position','decision','legal_ref','fee') ORDER BY f.id LIMIT 6
                """, new { r.Id }).Select(x => x.ToView()).ToList())).ToList();
    }

    public IReadOnlyList<TimelineEntry> Timeline(string kind, string name, DateTime? from, DateTime? to, IReadOnlyCollection<string>? kinds, int limit = 200)
    {
        var k = ProfileService.ParseKind(kind);
        var p = new DynamicParameters(new { name, limit = Math.Clamp(limit, 1, 1000) });
        var where = "";
        if (from is { } f) { where += " AND COALESCE(x.fact_date, substr(e.sent_utc,1,10)) >= @from"; p.Add("from", f.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)); }
        if (to is { } tt) { where += " AND COALESCE(x.fact_date, substr(e.sent_utc,1,10)) <= @to"; p.Add("to", tt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)); }
        if (kinds is { Count: > 0 })
        {
            var bad = kinds.Where(x => !InsightService.FactKinds.Contains(x)).ToList();
            if (bad.Count > 0) throw new ArgumentException($"Unknown fact kind(s): {string.Join(", ", bad)}. Use: {string.Join(", ", InsightService.FactKinds)}.");
            where += " AND x.kind IN @kinds";
            p.Add("kinds", kinds);
        }
        using var c = repo.Db.Open();
        return c.Query<Rows.TimelineEntryRow>($"""
            SELECT COALESCE(x.fact_date, substr(e.sent_utc,1,10)) AS date, x.kind, x.text, x.actor,
                   x.email_id AS emailid, x.thread_id AS threadid, t.subject AS threadsubject
            FROM thread_facts x JOIN threads t ON t.id = x.thread_id LEFT JOIN emails e ON e.id = x.email_id
            WHERE {ProfileService.ScopeSql(k)} {where}
            ORDER BY 1, x.id LIMIT @limit
            """, p).Select(r => r.ToRecord()).ToList();
    }

    public IReadOnlyList<(string Topic, int Threads)> Topics(string? kind, string? name, int limit = 50)
    {
        using var c = repo.Db.Open();
        var scope = string.IsNullOrWhiteSpace(kind) ? "1=1" : ProfileService.ScopeSql(ProfileService.ParseKind(kind));
        return c.Query<(string, int)>($"""
            SELECT x.topic, COUNT(*) FROM thread_topics x JOIN threads t ON t.id = x.thread_id
            WHERE {scope} GROUP BY x.topic COLLATE NOCASE ORDER BY 2 DESC, 1 LIMIT @limit
            """, new { name, limit = Math.Clamp(limit, 1, 500) }).ToList();
    }
}

/// <summary>
/// Mutable rows for Dapper: computed columns of an empty result have no SQLite type, which breaks Dapper's
/// constructor matching of positional records, so queries map to these and convert.
/// </summary>
internal static class Rows
{
    internal sealed class ServiceLineRow
    {
        public string Name { get; set; } = "";
        public string Keywords { get; set; } = "";
        public string FolderKeywords { get; set; } = "";
        public string? Note { get; set; }
        public long Threads { get; set; }
        public ServiceLine ToRecord() => new(Name, Keywords, FolderKeywords, Note, Threads);
    }

    internal sealed class FactRow
    {
        public const string Columns = "f.kind, f.text, f.fact_date AS date, f.actor, f.email_id AS emailid, f.thread_id AS threadid";
        public string Kind { get; set; } = "";
        public string Text { get; set; } = "";
        public string? Date { get; set; }
        public string? Actor { get; set; }
        public long EmailId { get; set; }
        public long ThreadId { get; set; }
        public FactView ToView() => new(Kind, Text, Date, Actor, EmailId, $"E{EmailId}/T{ThreadId}");
    }

    internal sealed class ScopeRow
    {
        public long Threads { get; set; }
        public long Emails { get; set; }
        public DateTime? First { get; set; }
        public DateTime? Last { get; set; }
        public long Analysed { get; set; }
        public long WithInsight { get; set; }
        public ScopeStats ToRecord() => new(Threads, Emails, First, Last, Analysed, WithInsight);
    }

    internal sealed class TimelineRow
    {
        public long ThreadId { get; set; }
        public DateTime? First { get; set; }
        public DateTime? Last { get; set; }
        public string Subject { get; set; } = "";
        public string? Issue { get; set; }
        public string? Outcome { get; set; }
        public long Emails { get; set; }
        public TimelineThread ToRecord() => new($"T{ThreadId}", ThreadId, First, Last, Subject, Issue, Outcome, Emails);
    }

    internal sealed class TimelineEntryRow
    {
        public string? Date { get; set; }
        public string Kind { get; set; } = "";
        public string Text { get; set; } = "";
        public string? Actor { get; set; }
        public long EmailId { get; set; }
        public long ThreadId { get; set; }
        public string ThreadSubject { get; set; } = "";
        public TimelineEntry ToRecord() => new(Date, Kind, Text, Actor, $"E{EmailId}/T{ThreadId}", ThreadSubject);
    }
}
