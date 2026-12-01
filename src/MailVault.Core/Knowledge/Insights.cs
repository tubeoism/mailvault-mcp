using System.Globalization;
using System.Text;
using System.Text.Json;
using Dapper;
using MailVault.Core.Analysis;
using MailVault.Core.Data;
using MailVault.Core.Domain;
using MailVault.Core.Text;

namespace MailVault.Core.Knowledge;

public sealed class InsightFact
{
    public string Kind { get; set; } = "";
    public string Text { get; set; } = "";
    public string? Date { get; set; }
    public string? Actor { get; set; }
    public long EmailId { get; set; }
}

/// <summary>What the AI returns for one thread in the insight pass.</summary>
public sealed class ThreadInsight
{
    public string Issue { get; set; } = "";
    public string? Approach { get; set; }
    public string? Outcome { get; set; }
    public List<string> ServiceLines { get; set; } = [];
    public List<string> Topics { get; set; } = [];
    public List<InsightFact> Facts { get; set; } = [];
}

public sealed record InsightClaimedThread(long ThreadId, string Group, string Entity, int EmailCount, IReadOnlyList<long> EmailIds, string Prompt);

public sealed record InsightClaim(string Instructions, IReadOnlyList<InsightClaimedThread> Threads, int Remaining);

public sealed record InsightProgress(int Eligible, int Done, int Pending, int Leased, int Failed);

public sealed class InsightValidationException(string message) : Exception(message);

/// <summary>
/// The knowledge pass: for threads already scored and holding at least one KEEP email, the AI extracts the issue, how the
/// firm handled it, the outcome, topics, service lines and dated facts that each cite the email they come from. It is a
/// separate pass from scoring (own prompt version), so changing it never re-scores the archive. A thread needs a (new)
/// insight when it has none, its insight is from an older prompt version, or it was re-analysed after gaining emails.
/// </summary>
public sealed class InsightService(Repository repo)
{
    public const string Version = "2026.11-k2";   // k2: attachment text excerpts in the prompt
    public const int AttachmentExcerptChars = 2_500, MaxAttachmentsPerEmail = 4;
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(30);
    public const int MaxPromptChars = 150_000;
    public static readonly IReadOnlyList<string> FactKinds =
        ["decision", "commitment", "deadline", "fee", "position", "dispute_signal", "legal_ref", "deliverable"];

    private const string NeedsInsight = """
        t.analysis_status = 2
        AND EXISTS (SELECT 1 FROM assessments a WHERE a.thread_id = t.id AND COALESCE(a.override_disposition, a.rule_disposition, a.ai_disposition) = 0)
        AND NOT EXISTS (SELECT 1 FROM thread_insights i WHERE i.thread_id = t.id AND i.version = @version AND i.insight_utc >= COALESCE(t.analyzed_utc, ''))
        """;

    private const string Eligible = """
        t.analysis_status = 2
        AND EXISTS (SELECT 1 FROM assessments a WHERE a.thread_id = t.id AND COALESCE(a.override_disposition, a.rule_disposition, a.ai_disposition) = 0)
        """;

    public InsightProgress Progress()
    {
        using var perfScope = Diagnostics.Perf.Measure("InsightService.Progress");
        using var c = repo.Db.Open();
        var p = new { version = Version, now = DateTime.UtcNow };
        return new InsightProgress(
            c.ExecuteScalar<int>($"SELECT COUNT(*) FROM threads t WHERE {Eligible}", p),
            c.ExecuteScalar<int>($"SELECT COUNT(*) FROM threads t WHERE {Eligible} AND NOT ({NeedsInsight})", p),
            c.ExecuteScalar<int>($"SELECT COUNT(*) FROM threads t WHERE {NeedsInsight}", p),
            c.ExecuteScalar<int>($"SELECT COUNT(*) FROM threads t WHERE {NeedsInsight} AND t.insight_status = 1 AND t.insight_lease_until > @now", p),
            c.ExecuteScalar<int>($"SELECT COUNT(*) FROM threads t WHERE {NeedsInsight} AND t.insight_status = 3", p));
    }

    public string Instructions(IReadOnlyList<string> serviceLines, string language) => $$"""
        You extract reusable professional knowledge from one email thread of a professional services firm (tax, accounting,
        audit, legal advisory) so colleagues can later find how a similar matter was handled. Write in {{(language == "en" ? "English" : "Vietnamese")}}.
        For EACH thread below, read its Prompt and call submit_insights with:
        {"Issue": "1-3 sentences: the client's question or problem",
         "Approach": "2-6 sentences: how the firm handled it — analysis, positions taken, legal basis, steps",
         "Outcome": "the result or status at the end of the thread ('Open' if unresolved)",
         "ServiceLines": [names from this list only: {{(serviceLines.Count == 0 ? "(none defined — leave empty)" : string.Join("; ", serviceLines))}}],
         "Topics": ["3-8 short topic tags, e.g. 'hoàn thuế GTGT', 'chi phí được trừ'"],
         "Facts": [{"Kind": "{{string.Join("|", FactKinds)}}", "Text": "...", "Date": "yyyy-MM-dd or null",
                    "Actor": "who (person or organisation)", "EmailId": 123}]}
        Rules:
        - Only what the emails state. Every fact cites the EmailId of the email that states it (one of the thread's EmailIds).
        - decision = something agreed or decided; commitment = a promise to do something; deadline = a due date; fee = amounts,
          quotes, invoices; position = a professional opinion given; legal_ref = a law/decree/circular/official letter cited
          (exact number and name); deliverable = a report/filing/document delivered; dispute_signal = a complaint,
          disagreement, refusal, claim or warning.
        - At most 15 facts, the most important first. No personal remarks or pleasantries.
        - A thread without professional substance: a one-sentence Issue, empty Facts.
        If you cannot finish a thread, call release_insights for it.
        """;

    /// <summary>
    /// Appended to the scoring instructions when <c>ai.combine_insights</c> is on: the same insight, sent as the "Insight" field
    /// of submit_analysis, so a kept thread is read once. Same fields and rules as the separate pass (same <see cref="Version"/>).
    /// </summary>
    public static string CombinedInstructions(IReadOnlyList<string> serviceLines, string language) => $$"""

        INSIGHT (same call, saves a second read): for a thread where you KEEP at least one email, also add to the submit_analysis
        object an "Insight" field — reusable professional knowledge, written in {{(language == "en" ? "English" : "Vietnamese")}}:
        "Insight": {"Issue": "1-3 sentences: the client's question or problem",
          "Approach": "2-6 sentences: how the firm handled it — analysis, positions taken, legal basis, steps",
          "Outcome": "the result or status at the end of the thread ('Open' if unresolved)",
          "ServiceLines": [names from this list only: {{(serviceLines.Count == 0 ? "(none defined — leave empty)" : string.Join("; ", serviceLines))}}],
          "Topics": ["3-8 short topic tags"],
          "Facts": [{"Kind": "{{string.Join("|", FactKinds)}}", "Text": "...", "Date": "yyyy-MM-dd or null", "Actor": "who", "EmailId": 123}]}
        Only what the emails state; every fact cites the EmailId of the email that states it; at most 15 facts, most important
        first. Omit "Insight" when every email is DELETE, for an INCREMENTAL UPDATE and for a TRUNCATED prompt (a separate
        insight pass reads those threads whole). A bad Insight never loses the scores: the reply says so and the thread waits for
        the insight pass.
        """;

    /// <summary>Default size of one claim (instructions + prompts), small enough for an agent's tool-result limit.</summary>
    public const int DefaultClaimChars = 50_000;

    /// <summary>
    /// Leases up to <paramref name="count"/> threads whose prompts fit in <paramref name="maxChars"/> together with the
    /// instructions. The first thread is always returned (cut to fit); a later one that does not fit goes back at once.
    /// </summary>
    public InsightClaim Claim(int count, string? group, string? client, string owner, int? maxChars = null)
    {
        count = Math.Clamp(count, 1, 10);
        var now = DateTime.UtcNow;
        var p = new DynamicParameters(new { version = Version, now, until = now + Lease, owner, count });
        var filter = "";
        if (AgentBridge.ParseGroup(group) is { } g) { filter += " AND t.\"group\" = @g"; p.Add("g", (int)g); }
        if (!string.IsNullOrWhiteSpace(client)) { filter += " AND t.client_name LIKE @client ESCAPE '!'"; p.Add("client", Data.SqlText.Contains(client)); }
        List<long> ids;
        using (var c = repo.Db.Open())
        using (var tx = c.BeginTransaction())
        {
            ids = c.Query<long>($"""
                SELECT t.id FROM threads t
                WHERE {NeedsInsight} AND t.insight_status <> 3 AND NOT (t.insight_status = 1 AND t.insight_lease_until > @now) {filter}
                ORDER BY CASE t."group" WHEN 3 THEN 1 ELSE 0 END, t.last_sent_utc DESC LIMIT @count
                """, p, tx).ToList();
            c.Execute("UPDATE threads SET insight_status = 1, insight_lease_until = @until, insight_lease_owner = @owner WHERE id = @id",
                ids.Select(id => new { id, until = now + Lease, owner }), tx);
            tx.Commit();
        }
        var lines = new ServiceLineService(repo).Names();
        var lang = Setup.WorkspaceSettings.Get(repo, Setup.WorkspaceSettings.Language);
        var instructions = Instructions(lines, lang);
        var left = Math.Clamp(maxChars ?? DefaultClaimChars, 10_000, 20 * MaxPromptChars) - instructions.Length;
        var threads = new List<InsightClaimedThread>();
        var unused = new List<long>();
        foreach (var id in ids)
        {
            var cap = Math.Min(MaxPromptChars, Math.Max(8_000, left));
            if (threads.Count > 0 && left < 8_000) { unused.Add(id); continue; }
            if (BuildPrompt(id, cap) is not { } t) continue;
            if (threads.Count > 0 && t.Prompt.Length > left) { unused.Add(id); continue; }
            threads.Add(t);
            left -= t.Prompt.Length;
        }
        if (unused.Count > 0) Release(unused);
        return new InsightClaim(instructions, threads, Math.Max(0, Progress().Pending - threads.Count));
    }

    private InsightClaimedThread? BuildPrompt(long threadId, int maxChars = MaxPromptChars)
    {
        var t = repo.GetThread(threadId);
        if (t is null) return null;
        var emails = repo.GetThreadEmails(threadId);
        if (emails.Count == 0) return null;
        Dictionary<long, (int? Score, int? Disp)> scores;
        using (var c = repo.Db.Open())
            scores = c.Query<(long Id, int? Score, int? Disp)>(
                "SELECT email_id, retention_score, COALESCE(override_disposition, rule_disposition, ai_disposition) FROM assessments WHERE thread_id=@threadId", new { threadId })
                .ToDictionary(x => x.Id, x => (x.Score, x.Disp));
        List<(long EmailId, string FileName, string Text)> excerpts;
        using (var c = repo.Db.Open())
            excerpts = c.Query<(long, string, string)>("""
                SELECT a.email_id, a.file_name, substr(x.text, 1, @chars) FROM attachments a JOIN attachment_texts x ON x.id = a.text_id
                JOIN emails e ON e.id = a.email_id WHERE e.thread_id = @threadId AND x.status = 'ok' ORDER BY a.email_id, a.ordinal
                """, new { threadId, chars = AttachmentExcerptChars + 1 }).ToList();
        var sb = new StringBuilder();
        sb.Append("Thread subject: ").AppendLine(t.Subject);
        sb.Append("Classification: ").Append(t.Group.ToString().ToUpperInvariant()).Append(" / ").AppendLine(t.EntityName);
        if (t.ProblemContext is not null) sb.Append("Earlier AI summary: ").AppendLine(t.ProblemContext);
        sb.AppendLine();
        // Below the full limit (a small claim budget) every email still keeps a short share instead of 1,500 characters.
        var perEmail = Math.Max(maxChars < MaxPromptChars ? 300 : 1_500, (maxChars - 2_000) / emails.Count);
        for (int i = 0; i < emails.Count; i++)
        {
            var e = emails[i];
            var body = AnalysisPrompt.BodyFor(e, i == 0);
            scores.TryGetValue(e.Id, out var s);
            // Emails judged DELETE are shown short: they rarely carry the substance.
            var cap = s.Disp == 1 ? Math.Min(400, perEmail) : perEmail;
            sb.Append("=== EmailId: ").Append(e.Id).Append(" · ").Append(e.SentUtc?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "?")
              .Append(" · ").Append(string.IsNullOrWhiteSpace(e.SenderName) ? e.SenderAddress : $"{e.SenderName} <{e.SenderAddress}>")
              .Append(s.Score is { } sc ? $" · score {sc}" : "").AppendLine(" ===");
            if (e.AttachmentNames.Length > 0) sb.Append("Attachments: ").AppendLine(e.AttachmentNames);
            sb.AppendLine(TextNormalizer.Truncate(body, cap));
            if (s.Disp != 1)
                foreach (var a in excerpts.Where(x => x.EmailId == e.Id).Take(MaxAttachmentsPerEmail))
                    sb.Append("[Attachment: ").Append(a.FileName).AppendLine("]").AppendLine(TextNormalizer.Truncate(a.Text, Math.Min(AttachmentExcerptChars, perEmail)));
            sb.AppendLine();
        }
        return new InsightClaimedThread(threadId, t.Group.ToString().ToUpperInvariant(), t.EntityName, emails.Count,
            emails.Select(e => e.Id).ToList(), sb.ToString());
    }

    /// <summary>Validates and stores one insight; returns warnings (e.g. unknown service lines that were ignored).</summary>
    public IReadOnlyList<string> Submit(long threadId, ThreadInsight insight, string model = "cli")
    {
        var emailIds = repo.GetThreadEmailIds(threadId).ToHashSet();
        if (emailIds.Count == 0) throw new InsightValidationException($"Thread {threadId} not found or empty.");
        var warnings = new List<string>();
        var issue = (insight.Issue ?? "").Trim();
        if (issue.Length == 0) throw new InsightValidationException("Issue is required.");
        if (issue.Length > 3000) throw new InsightValidationException("Issue is too long (max 3000 characters).");
        if (insight.Facts.Count > 25) throw new InsightValidationException("At most 25 facts.");
        var facts = new List<InsightFact>();
        foreach (var f in insight.Facts)
        {
            var kind = (f.Kind ?? "").Trim().ToLowerInvariant();
            if (!FactKinds.Contains(kind)) throw new InsightValidationException($"Fact kind '{f.Kind}' is not one of {string.Join(", ", FactKinds)}.");
            if (string.IsNullOrWhiteSpace(f.Text)) throw new InsightValidationException("Every fact needs Text.");
            if (!emailIds.Contains(f.EmailId)) throw new InsightValidationException($"Fact cites EmailId {f.EmailId}, which is not in thread {threadId}.");
            string? date = null;
            if (!string.IsNullOrWhiteSpace(f.Date) && !string.Equals(f.Date, "null", StringComparison.OrdinalIgnoreCase))
            {
                if (!DateTime.TryParseExact(f.Date.Trim(), ["yyyy-MM-dd", "yyyy-MM", "yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                    throw new InsightValidationException($"Fact date '{f.Date}' must be yyyy-MM-dd.");
                date = d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }
            facts.Add(new InsightFact { Kind = kind, Text = TextNormalizer.Truncate(f.Text.Trim(), 1000), Date = date, Actor = Blank(f.Actor), EmailId = f.EmailId });
        }
        var topics = insight.Topics.Select(t => (t ?? "").Trim()).Where(t => t.Length > 0)
            .Select(t => TextNormalizer.Truncate(t, 60)).Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToList();
        var known = new ServiceLineService(repo).Names().ToDictionary(n => n, StringComparer.OrdinalIgnoreCase);
        var lines = new List<string>();
        foreach (var l in insight.ServiceLines.Select(l => (l ?? "").Trim()).Where(l => l.Length > 0))
            if (known.TryGetValue(l, out var name)) lines.Add(name);
            else warnings.Add($"Service line '{l}' is not defined and was ignored.");

        var now = DateTime.UtcNow;
        using var c = repo.Db.Open();
        using var tx = c.BeginTransaction();
        var p = new
        {
            threadId, issue, approach = Blank(insight.Approach), outcome = Blank(insight.Outcome), topics = string.Join("; ", topics),
            facts = string.Join("\n", facts.Select(f => f.Text)), version = Version, model, now,
        };
        c.Execute("""
            INSERT INTO thread_insights(thread_id, issue, approach, outcome, topics, facts, version, model, insight_utc)
            VALUES(@threadId, @issue, @approach, @outcome, @topics, @facts, @version, @model, @now)
            ON CONFLICT(thread_id) DO UPDATE SET issue=excluded.issue, approach=excluded.approach, outcome=excluded.outcome,
              topics=excluded.topics, facts=excluded.facts, version=excluded.version, model=excluded.model, insight_utc=excluded.insight_utc
            """, p, tx);
        c.Execute("DELETE FROM thread_topics WHERE thread_id=@threadId; DELETE FROM thread_facts WHERE thread_id=@threadId; DELETE FROM thread_service_lines WHERE thread_id=@threadId AND source='ai';",
            new { threadId }, tx);
        c.Execute("INSERT OR IGNORE INTO thread_topics(thread_id, topic) VALUES(@threadId, @topic)", topics.Select(topic => new { threadId, topic }), tx);
        c.Execute("INSERT INTO thread_facts(thread_id, kind, text, fact_date, actor, email_id) VALUES(@threadId, @Kind, @Text, @Date, @Actor, @EmailId)",
            facts.Select(f => new { threadId, f.Kind, f.Text, f.Date, f.Actor, f.EmailId }), tx);
        c.Execute("INSERT OR IGNORE INTO thread_service_lines(thread_id, service_line, source) VALUES(@threadId, @line, 'ai')",
            lines.Distinct().Select(line => new { threadId, line }), tx);
        c.Execute("UPDATE threads SET insight_status=0, insight_lease_until=NULL, insight_lease_owner=NULL WHERE id=@threadId", new { threadId }, tx);
        tx.Commit();
        return warnings;
    }

    public string Submit(long threadId, string json)
    {
        ThreadInsight? i;
        try { i = JsonSerializer.Deserialize<ThreadInsight>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }); }
        catch (JsonException ex) { return "ERROR: invalid JSON — " + ex.Message; }
        if (i is null) return "ERROR: empty insight.";
        try
        {
            var w = Submit(threadId, i);
            return w.Count == 0 ? $"OK: insight of thread {threadId} saved." : $"OK with warnings: {string.Join(" ", w)}";
        }
        catch (InsightValidationException ex) { return "ERROR: " + ex.Message; }
    }

    public void Release(IEnumerable<long> threadIds)
    {
        using var c = repo.Db.Open();
        c.Execute("UPDATE threads SET insight_status=0, insight_lease_until=NULL, insight_lease_owner=NULL WHERE id=@id AND insight_status=1",
            threadIds.Select(id => new { id }));
    }

    public InsightView? Get(long threadId)
    {
        using var c = repo.Db.Open();
        var i = c.QuerySingleOrDefault<InsightRow>("SELECT thread_id, issue, approach, outcome, version, model, insight_utc FROM thread_insights WHERE thread_id=@threadId", new { threadId });
        if (i is null) return null;
        var topics = c.Query<string>("SELECT topic FROM thread_topics WHERE thread_id=@threadId ORDER BY topic", new { threadId }).ToList();
        var facts = c.Query<Rows.FactRow>($"SELECT {Rows.FactRow.Columns} FROM thread_facts f WHERE f.thread_id=@threadId ORDER BY f.id",
            new { threadId }).Select(r => r.ToView()).ToList();
        return new InsightView(threadId, i.Issue, i.Approach, i.Outcome, topics, new ServiceLineService(repo).ForThread(threadId), facts, i.Version, i.InsightUtc);
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private sealed class InsightRow
    {
        public long ThreadId { get; set; }
        public string Issue { get; set; } = "";
        public string? Approach { get; set; }
        public string? Outcome { get; set; }
        public string Version { get; set; } = "";
        public string? Model { get; set; }
        public string InsightUtc { get; set; } = "";
    }
}

public sealed record FactView(string Kind, string Text, string? Date, string? Actor, long EmailId, string Citation);

public sealed record InsightView(long ThreadId, string Issue, string? Approach, string? Outcome, IReadOnlyList<string> Topics,
    IReadOnlyList<string> ServiceLines, IReadOnlyList<FactView> Facts, string Version, string InsightUtc);
