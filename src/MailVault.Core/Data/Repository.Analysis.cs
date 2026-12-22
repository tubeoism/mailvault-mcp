using System.Data;
using Dapper;
using Microsoft.Data.Sqlite;
using MailVault.Core.Domain;

namespace MailVault.Core.Data;

public sealed partial class Repository
{
    // ------------------------------------------------------------------ analysis
    public ThreadRecord? GetThread(long id, IDbConnection? conn = null)
    {
        var c = conn ?? Db.Open();
        try { return c.QuerySingleOrDefault<ThreadRecord>("SELECT * FROM threads WHERE id=@id", new { id }); }
        finally { if (conn is null) c.Dispose(); }
    }

    /// <summary>Emails of a thread decided by a retention rule without the AI (assessments with source 'rule').</summary>
    public HashSet<long> GetRuleDecidedEmailIds(long threadId, IDbConnection? conn = null)
    {
        var c = conn ?? Db.Open();
        try
        {
            return c.Query<long>("SELECT email_id FROM assessments WHERE thread_id=@threadId AND source=@src",
                new { threadId, src = EmailAssessment.SourceRule }).ToHashSet();
        }
        finally { if (conn is null) c.Dispose(); }
    }

    public HashSet<long> GetAssessedEmailIds(long threadId, IDbConnection? conn = null)
    {
        var c = conn ?? Db.Open();
        try
        {
            return c.Query<long>("""
                SELECT a.email_id FROM assessments a JOIN emails e ON e.id=a.email_id WHERE e.thread_id=@threadId AND a.source<>'stale'
                """, new { threadId }).ToHashSet();
        }
        finally { if (conn is null) c.Dispose(); }
    }

    /// <summary>Status a thread returns to when its lease is released: NeedsUpdate if it already has a summary.</summary>
    private const string IdleStatusSql = "CASE WHEN problem_context IS NOT NULL THEN 5 ELSE 0 END";

    /// <summary>
    /// Atomically leases up to <paramref name="count"/> threads to analyse (expired leases are reclaimed). Threads handed back
    /// with <see cref="DeferThreads"/> come last while their wait lasts. Newest threads first within a group. A thread of any
    /// length can be leased: a long one is scored in parts (<see cref="Analysis.AnalysisService.MaxEmailsPerPart"/>).
    /// </summary>
    public IReadOnlyList<long> ClaimThreads(int count, string owner, TimeSpan lease, Analysis.ClaimFilter? filter = null) =>
        SqliteBusy.Retry(() => ClaimThreadsCore(count, owner, lease, filter ?? new Analysis.ClaimFilter()));

    private IReadOnlyList<long> ClaimThreadsCore(int count, string owner, TimeSpan lease, Analysis.ClaimFilter filter)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction(deferred: false);
        var now = DateTime.UtcNow;
        var (where, p) = ClaimFilterSql(filter);
        p.Add("now", now);
        p.Add("count", count);
        var ids = c.Query<long>($"""
            SELECT id FROM threads t
            WHERE (analysis_status IN (0,5) OR (analysis_status=1 AND lease_until_utc < @now))
              AND "group" <> 0 {where}
            ORDER BY CASE WHEN claim_deferred_until_utc > @now THEN 1 ELSE 0 END, "group", last_sent_utc DESC, id LIMIT @count
            """, p, tx).ToList();
        c.Execute("UPDATE threads SET analysis_status=1, lease_until_utc=@until, lease_owner=@owner WHERE id=@id",
            ids.Select(id => new { id, until = now + lease, owner }), tx);
        tx.Commit();
        return ids;
    }

    /// <summary>Returns leased threads to the queue at once (e.g. the part of a claim that did not fit its budget).</summary>
    /// <summary>The owner of a thread's lease while it is still running; null when the thread is not leased or the lease expired.</summary>
    public string? GetActiveLeaseOwner(long threadId)
    {
        using var c = Db.Open();
        return c.ExecuteScalar<string?>(
            "SELECT lease_owner FROM threads WHERE id=@threadId AND analysis_status=1 AND lease_until_utc >= @now",
            new { threadId, now = DateTime.UtcNow });
    }

    public void ReleaseThreads(IEnumerable<long> ids) =>
        SqliteBusy.Retry(() => ReleaseThreadsCore(ids));

    private void ReleaseThreadsCore(IEnumerable<long> ids)
    {
        using var c = Db.Open();
        c.Execute($"UPDATE threads SET analysis_status={IdleStatusSql}, lease_until_utc=NULL, lease_owner=NULL WHERE id=@id AND analysis_status=1",
            ids.Select(id => new { id }));
    }

    /// <summary>First wait of a thread an agent hands back; it doubles with each further release (up to a day).</summary>
    public static readonly TimeSpan DeferBase = TimeSpan.FromHours(2);

    /// <summary>How long a thread handed back after <paramref name="releases"/> earlier releases waits (scoring and insights).</summary>
    internal static TimeSpan DeferWait(int releases) =>
        TimeSpan.FromTicks(Math.Min(TimeSpan.FromHours(24).Ticks, DeferBase.Ticks << Math.Clamp(releases, 0, 4)));

    /// <summary>
    /// Returns threads an agent could not finish to the queue and lets them wait (2 h, 4 h, … up to 24 h) before a claim offers
    /// them ahead of other threads again, so the next claim does not get the same thread straight back. Returns how many.
    /// </summary>
    public int DeferThreads(IEnumerable<long> ids) => SqliteBusy.Retry(() =>
    {
        var list = ids.Distinct().ToList();
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        var now = DateTime.UtcNow;
        var n = 0;
        foreach (var id in list)
        {
            var releases = c.ExecuteScalar<int?>("SELECT claim_releases FROM threads WHERE id=@id AND analysis_status=1", new { id }, tx);
            if (releases is null) continue;
            var wait = DeferWait(releases.Value);
            n += c.Execute($"""
                UPDATE threads SET analysis_status={IdleStatusSql}, lease_until_utc=NULL, lease_owner=NULL,
                  claim_releases=claim_releases+1, claim_deferred_until_utc=@until WHERE id=@id
                """, new { id, until = now + wait }, tx);
        }
        tx.Commit();
        return n;
    });

    /// <summary>Provenance of a saved analysis.</summary>
    public sealed record AnalysisMeta(string Model, string PromptVersion, bool Truncated, bool Incremental,
        long? InputTokens = null, long? OutputTokens = null);

    public void SaveAnalysis(long threadId, string problemContext, string professionalExchangeJson, string model,
        IEnumerable<EmailAssessment> assessments, long? inputTokens = null, long? outputTokens = null) =>
        SaveAnalysis(threadId, problemContext, professionalExchangeJson, assessments,
            new AnalysisMeta(model, Analysis.AnalysisPrompt.Version, false, false, inputTokens, outputTokens));

    /// <summary>
    /// Stores an analysis. Only the given emails' assessments are written (an incremental update leaves earlier ones as they
    /// are; manual overrides are always kept). The thread ends Done only if every live email has an assessment — emails
    /// added while it was being analysed keep it at NeedsUpdate. Token counts accumulate across runs.
    /// </summary>
    public void SaveAnalysis(long threadId, string problemContext, string professionalExchangeJson,
        IEnumerable<EmailAssessment> assessments, AnalysisMeta meta) =>
        SqliteBusy.Retry(() => SaveAnalysisCore(threadId, problemContext, professionalExchangeJson, assessments.ToList(), meta));

    private void SaveAnalysisCore(long threadId, string problemContext, string professionalExchangeJson,
        IReadOnlyList<EmailAssessment> assessments, AnalysisMeta meta)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        var now = DateTime.UtcNow;
        c.Execute("""
            INSERT INTO assessments(email_id,thread_id,retention_score,ai_disposition,rationale,source,model,prompt_version,assessed_utc)
            VALUES(@EmailId,@threadId,@RetentionScore,@AiDisposition,@Rationale,@Source,@model,@promptVersion,@now)
            ON CONFLICT(email_id) DO UPDATE SET thread_id=excluded.thread_id, retention_score=excluded.retention_score,
              ai_disposition=excluded.ai_disposition, rationale=excluded.rationale, source=excluded.source,
              model=excluded.model, prompt_version=excluded.prompt_version, assessed_utc=excluded.assessed_utc
            """, assessments.Select(a => new
            {
                a.EmailId, threadId, a.RetentionScore, AiDisposition = (int)a.AiDisposition, a.Rationale,
                Source = string.IsNullOrEmpty(a.Source) ? EmailAssessment.SourceAi : a.Source,
                model = meta.Model, promptVersion = meta.PromptVersion, now,
            }), tx);
        var unassessed = c.ExecuteScalar<long>("""
            SELECT COUNT(*) FROM emails e WHERE e.thread_id=@threadId AND e.purged=0
              AND NOT EXISTS (SELECT 1 FROM assessments a WHERE a.email_id=e.id AND a.source<>'stale')
            """, new { threadId }, tx);
        c.Execute("""
            UPDATE threads SET analysis_status=@status, problem_context=@problemContext, professional_exchange_json=@professionalExchangeJson,
              analysis_model=@model, analysis_error=NULL, lease_until_utc=NULL, lease_owner=NULL,
              input_tokens=COALESCE(input_tokens,0)+COALESCE(@inputTokens,0), output_tokens=COALESCE(output_tokens,0)+COALESCE(@outputTokens,0),
              analyzed_utc=@now,
              -- an incremental update scores only the new emails: a thread scored under other criteria keeps that
              -- version, so it is still found for re-scoring
              prompt_version=CASE WHEN @incremental AND prompt_version IS NOT NULL THEN prompt_version ELSE @promptVersion END,
              truncated=CASE WHEN @incremental THEN MAX(truncated,@truncated) ELSE @truncated END,
              analyzed_email_count=(SELECT COUNT(*) FROM emails e WHERE e.thread_id=@threadId AND e.purged=0)
            WHERE id=@threadId
            """, new
            {
                threadId, problemContext, professionalExchangeJson, model = meta.Model,
                inputTokens = meta.InputTokens, outputTokens = meta.OutputTokens, now,
                promptVersion = meta.PromptVersion, truncated = meta.Truncated ? 1 : 0, incremental = meta.Incremental ? 1 : 0,
                status = unassessed == 0 ? (int)AnalysisStatus.Done : (int)AnalysisStatus.NeedsUpdate,
            }, tx);
        tx.Commit();
    }

    /// <summary>Closes a thread whose emails are all assessed already (nothing left to send to the AI).</summary>
    public void MarkAnalysisDone(long threadId) => SqliteBusy.Retry(() =>
    {
        using var c = Db.Open();
        c.Execute("UPDATE threads SET analysis_status=2, lease_until_utc=NULL, lease_owner=NULL WHERE id=@threadId", new { threadId });
    });

    /// <summary>
    /// Stores the KEEP threshold (ai.threshold) and recomputes the AI dispositions from the scores in ONE transaction, so the
    /// setting and the decisions never disagree (overrides and rule decisions untouched). The single entry point for MCP,
    /// update_settings and the desktop app.
    /// </summary>
    public void SetThreshold(int threshold)
    {
        if (threshold is < 1 or > 5) throw new ArgumentException("threshold must be 1–5.");
        SqliteBusy.Retry(() => SetThresholdCore(threshold));
    }

    private void SetThresholdCore(int threshold)
    {
        using var perfScope = Diagnostics.Perf.Measure("Repository.SetThreshold");
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        c.Execute("INSERT INTO settings(key,value) VALUES('ai.threshold',@v) ON CONFLICT(key) DO UPDATE SET value=excluded.value",
            new { v = threshold.ToString(System.Globalization.CultureInfo.InvariantCulture) }, tx);
        c.Execute("UPDATE assessments SET ai_disposition = CASE WHEN retention_score >= @threshold THEN 0 ELSE 1 END WHERE source <> @rule",
            new { threshold, rule = EmailAssessment.SourceRule }, tx);
        Audit(c, tx, "threshold", "settings", "ai.threshold", threshold.ToString(System.Globalization.CultureInfo.InvariantCulture));
        tx.Commit();
    }
}
