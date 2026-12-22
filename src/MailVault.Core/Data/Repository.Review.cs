using System.Data;
using Dapper;
using Microsoft.Data.Sqlite;
using MailVault.Core.Domain;

namespace MailVault.Core.Data;

public sealed partial class Repository
{
    // ------------------------------------------------------------------ review
    /// <summary>The most threads the review list shows at once.</summary>
    public const int ReviewListLimit = 5000;

    public IReadOnlyList<ThreadListItem> QueryThreads(string? search = null, ThreadGroup? group = null, int limit = ReviewListLimit) =>
        QueryThreads(new ThreadQuery(search, group, Limit: limit));

    /// <summary>Threads for the review list: words, group and any of the selected clients / projects / internal topics.</summary>
    public IReadOnlyList<ThreadListItem> QueryThreads(ThreadQuery q)
    {
        using var perfScope = Diagnostics.Perf.Measure("Repository.QueryThreads");
        using var c = Db.Open();
        var where = new ThreadWhere(new DynamicParameters(new { limit = q.Limit }))
            .Group(q.Group).Text(q.Search)
            .Clients(q.Clients, q.ClientUnlabeled).Projects(q.Projects, q.ProjectUnlabeled).Topics(q.Topics, q.TopicUnlabeled);
        return c.Query<ThreadListItem>($"""
            SELECT t.id, t.subject, t."group" AS "Group",
                   CASE t."group" WHEN 1 THEN COALESCE(t.client_name,'')
                                  WHEN 2 THEN COALESCE(t.project_name,'') ||
                                       CASE WHEN t.project_kind='oneoff' AND t.client_name IS NOT NULL THEN ' (KH: ' || t.client_name || ')' ELSE '' END
                                  ELSE COALESCE(t.internal_topic,'General Internal') END AS entity_name,
                   t.first_sent_utc, t.last_sent_utc, t.email_count, t.analysis_status,
                   (SELECT MAX(retention_score) FROM assessments a WHERE a.thread_id=t.id) AS max_score,
                   (SELECT COUNT(*) FROM assessments a WHERE a.thread_id=t.id AND {SqlText.FinalA}=0) AS keep_count,
                   (SELECT COUNT(*) FROM assessments a WHERE a.thread_id=t.id AND {SqlText.FinalA}=1) AS delete_count
            FROM threads t
            WHERE {where.Sql}
            ORDER BY t."group", entity_name, t.last_sent_utc DESC
            LIMIT @limit
            """, where.Parameters).ToList();
    }

    /// <summary>The client, project and internal-topic labels in use on threads, with their thread counts (unlabeled = "").</summary>
    public ThreadLabels ListThreadLabels()
    {
        using var perfScope = Diagnostics.Perf.Measure("Repository.ListThreadLabels");
        using var c = Db.Open();
        IReadOnlyList<LabelCount> Of(string column) => c.Query<LabelCount>(
            $"SELECT COALESCE(NULLIF({column}, ''), '') AS name, COUNT(*) AS threads FROM threads GROUP BY 1 ORDER BY 1 COLLATE NOCASE").ToList();
        return new ThreadLabels(Of("client_name"), Of("project_name"), Of("internal_topic"));
    }

    /// <summary>Each (group, client, project, topic) combination in use with its thread count: the basis of filters that depend on each other.</summary>
    public ThreadLabelIndex ListThreadLabelCombos()
    {
        using var perfScope = Diagnostics.Perf.Measure("Repository.ListThreadLabelCombos");
        using var c = Db.Open();
        return new ThreadLabelIndex(c.Query<ThreadLabelCombo>("""
            SELECT "group" AS "Group", COALESCE(client_name, '') AS client, COALESCE(project_name, '') AS project,
                   COALESCE(internal_topic, '') AS topic, COUNT(*) AS threads
            FROM threads GROUP BY 1, 2, 3, 4
            """).ToList());
    }

    public IReadOnlyList<EmailWithAssessment> GetThreadEmailsWithAssessments(long threadId)
    {
        using var perfScope = Diagnostics.Perf.Measure("Repository.GetThreadEmailsWithAssessments");
        using var c = Db.Open();
        return GetThreadEmailsWithAssessmentsInternal(threadId, c);
    }

    internal IReadOnlyList<EmailWithAssessment> GetThreadEmailsWithAssessmentsInternal(long threadId, IDbConnection c)
    {
        var emails = GetThreadEmails(threadId, c);
        var assess = c.Query<EmailAssessment>("SELECT * FROM assessments WHERE thread_id=@threadId", new { threadId })
            .ToDictionary(a => a.EmailId);
        return emails.Select(e => new EmailWithAssessment(e, assess.GetValueOrDefault(e.Id))).ToList();
    }

    /// <summary>
    /// Manual KEEP/DELETE (null = back to the AI decision) for many emails in one transaction, audited with the reason.
    /// Returns how many were updated and how many have no assessment yet (cannot be overridden before analysis).
    /// </summary>
    public (int Updated, int NotAssessed) SetOverrides(IReadOnlyCollection<long> emailIds, Disposition? disposition, string? reason) =>
        SqliteBusy.Retry(() =>
        {
            using var c = Db.Open();
            using var tx = c.BeginTransaction();
            var now = disposition is null ? (DateTime?)null : DateTime.UtcNow;
            var n = c.Execute("UPDATE assessments SET override_disposition=@d, override_utc=@now WHERE email_id=@id",
                emailIds.Select(id => new { id, d = (int?)disposition, now }), tx);
            Audit(c, tx, "override", "email", emailIds.Count == 1 ? emailIds.First().ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : $"{emailIds.Count} emails",
                $"{disposition?.ToString().ToUpperInvariant() ?? "cleared (AI decision)"}{(string.IsNullOrWhiteSpace(reason) ? "" : " — " + reason)}");
            tx.Commit();
            return (n, emailIds.Count - n);
        });

    public void SetOverride(long emailId, Disposition? disposition) => SetOverrides([(emailId, disposition)]);

    /// <summary>Several overrides in one transaction (one lock wait, one commit), each audited.</summary>
    public void SetOverrides(IReadOnlyList<(long EmailId, Disposition? Disposition)> changes) =>
        SqliteBusy.Retry(() =>
        {
            using var c = Db.Open();
            using var tx = c.BeginTransaction();
            foreach (var (emailId, disposition) in changes) SetOverrideCore(c, tx, emailId, disposition);
            tx.Commit();
        });

    private void SetOverrideCore(SqliteConnection c, SqliteTransaction tx, long emailId, Disposition? disposition)
    {
        c.Execute("UPDATE assessments SET override_disposition=@d, override_utc=@now WHERE email_id=@emailId",
            new { emailId, d = (int?)disposition, now = disposition is null ? (DateTime?)null : DateTime.UtcNow }, tx);
        Audit(c, tx, "override", "email", emailId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            disposition?.ToString().ToUpperInvariant() ?? "cleared (AI decision)");
    }

    /// <summary>
    /// One statement (one snapshot of the database), one pass per table, each over a covering index. The threads are counted
    /// per (group, status) in index order first: SUM(CASE …) over every row was slower than the counts it replaced.
    /// </summary>
    internal const string StatsSql = $"""
        SELECT s.*, e.*, o.*, t.*, a.* FROM
          (SELECT COUNT(*) AS sources, COUNT(*) FILTER (WHERE status='done') AS sources_done,
                  COALESCE(SUM(duplicate_items),0) AS duplicates, COALESCE(SUM(skipped_items),0) AS skipped,
                  COALESCE(SUM(error_items),0) AS errors FROM sources) s,
          (SELECT COUNT(*) AS emails FROM emails WHERE purged=0) e,
          (SELECT COUNT(*) AS occurrences FROM email_occurrences) o,
          (SELECT COALESCE(SUM(n),0) AS threads,
                  COALESCE(SUM(n) FILTER (WHERE status=2),0) AS threads_analyzed,
                  COALESCE(SUM(n) FILTER (WHERE status IN (0,1,5)),0) AS threads_pending,
                  COALESCE(SUM(n) FILTER (WHERE status=5),0) AS threads_needing_update,
                  COALESCE(SUM(n) FILTER (WHERE grp=1),0) AS client,
                  COALESCE(SUM(n) FILTER (WHERE grp=2),0) AS project,
                  COALESCE(SUM(n) FILTER (WHERE grp=3),0) AS internal
           FROM (SELECT "group" AS grp, analysis_status AS status, COUNT(*) AS n FROM threads GROUP BY "group", analysis_status)) t,
          (SELECT COUNT(*) FILTER (WHERE {SqlText.Final}=0) AS keep, COUNT(*) FILTER (WHERE {SqlText.Final}=1) AS "delete" FROM assessments) a
        """;

    public PipelineStats GetStats()
    {
        using var perfScope = Diagnostics.Perf.Measure("Repository.GetStats");
        using var c = Db.Open();
        return c.QuerySingle<PipelineStats>(StatsSql);
    }

    /// <summary>
    /// What is left to send to the AI (for token/cost estimation): every email of a thread never analysed, only the
    /// unassessed emails of a thread that needs an update. Emails a retention rule decided (score 0) are never sent.
    /// </summary>
    public (long Threads, long Emails, long Chars) GetPendingVolume(ThreadGroup? group = null) =>
        GetPendingVolume(new Analysis.ClaimFilter(group));

    /// <inheritdoc cref="GetPendingVolume(ThreadGroup?)"/>
    public (long Threads, long Emails, long Chars) GetPendingVolume(Analysis.ClaimFilter filter) =>
        GetPendingVolumeByGroup(filter).Values.Aggregate((Threads: 0L, Emails: 0L, Chars: 0L),
            (s, g) => (s.Threads + g.Threads, s.Emails + g.Emails, s.Chars + g.Chars));

    /// <summary><see cref="GetPendingVolume(ThreadGroup?)"/> of each group in one pass (a group with nothing left is absent).</summary>
    public IReadOnlyDictionary<ThreadGroup, (long Threads, long Emails, long Chars)> GetPendingVolumeByGroup(Analysis.ClaimFilter filter)
    {
        using var perfScope = Diagnostics.Perf.Measure("Repository.GetPendingVolume");
        using var c = Db.Open();
        var (where, p) = ClaimFilterSql(filter);
        // retention_score 0 = decided by a rule (score is in the covering index, source is not)
        var volume = c.Query<(int Group, long Threads, long Emails, long Chars)>($"""
            SELECT t."group", COUNT(DISTINCT t.id),
                   COALESCE(SUM(CASE WHEN (t.problem_context IS NULL AND COALESCE(a.retention_score,1)<>0) OR a.email_id IS NULL THEN 1 ELSE 0 END),0),
                   COALESCE(SUM(CASE WHEN (t.problem_context IS NULL AND COALESCE(a.retention_score,1)<>0) OR a.email_id IS NULL THEN e.text_len + 80 ELSE 0 END),0)
            FROM threads t JOIN emails e ON e.thread_id=t.id AND e.purged=0
            LEFT JOIN assessments a INDEXED BY ix_assess_search_cols ON a.email_id=e.id
            WHERE t.analysis_status IN (0,1,3,5) AND t."group"<>0 {where}
            GROUP BY t."group"
            """, p).ToDictionary(x => (ThreadGroup)x.Group, x => (x.Threads, x.Emails, x.Chars));
        // Emails scored again although their thread keeps its summary (RetentionRules.Apply): not visible in the index above.
        foreach (var (g, emails, chars) in c.Query<(int Group, long Emails, long Chars)>($"""
            SELECT t."group", COUNT(*), COALESCE(SUM(e.text_len + 80),0)
            FROM threads t JOIN assessments a ON a.thread_id=t.id JOIN emails e ON e.id=a.email_id
            WHERE t.analysis_status=5 AND t.problem_context IS NOT NULL AND t."group"<>0 AND e.purged=0 AND a.source='stale' {where}
            GROUP BY t."group"
            """, p))
        {
            var v = volume.GetValueOrDefault((ThreadGroup)g);
            volume[(ThreadGroup)g] = (v.Threads, v.Emails + emails, v.Chars + chars);
        }
        return volume;
    }

    /// <summary>Emails decided by an "always delete" retention rule without being sent to the AI.</summary>
    public long CountRuleDecided()
    {
        using var c = Db.Open();
        return c.ExecuteScalar<long>("SELECT COUNT(*) FROM assessments WHERE source=@src", new { src = EmailAssessment.SourceRule });
    }
}
