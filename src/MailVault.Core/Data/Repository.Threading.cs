using System.Data;
using Dapper;
using Microsoft.Data.Sqlite;
using MailVault.Core.Domain;

namespace MailVault.Core.Data;

public sealed partial class Repository
{
    // ------------------------------------------------------------------ threading
    /// <summary>
    /// Headers of every email, purged ones included: a purged email still links its conversation together, so purging
    /// never splits a thread or changes its id.
    /// </summary>
    public IEnumerable<EmailRecord> StreamEmailHeaders(IDbConnection c) =>
        c.Query<EmailRecord>("""
            SELECT id, message_id, in_reply_to, "references", conversation_root, subject, normalized_subject, sent_utc,
                   sender_address, to_list, cc_list, bcc_list, thread_id
            FROM emails
            """, buffered: false);

    /// <summary>
    /// Persists a thread rebuild with minimal invalidation:
    /// <list type="bullet">
    /// <item>thread ids are stable — a conversation keeps the id of the old thread holding most of its emails;</item>
    /// <item>assessments are never discarded — they follow their email;</item>
    /// <item>an analysed thread that gained emails becomes <see cref="AnalysisStatus.NeedsUpdate"/>: only the new
    /// emails are sent to the AI, together with the previous summary.</item>
    /// </list>
    /// </summary>
    /// <param name="emailToComponent">email id → component key (any id unique per conversation, e.g. smallest email id).</param>
    public void ApplyThreads(IReadOnlyDictionary<long, long> emailToComponent) =>
        SqliteBusy.Retry(() => ApplyThreadsCore(emailToComponent));

    private sealed class OldThread
    {
        public long Id { get; set; }
        public int AnalysisStatus { get; set; }
        public string? ProblemContext { get; set; }
    }

    private void ApplyThreadsCore(IReadOnlyDictionary<long, long> emailToComponent)
    {
        using var perfScope = Diagnostics.Perf.Measure("Repository.ApplyThreadsCore");
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        var now = DateTime.UtcNow;
        var old = new Dictionary<long, long?>();
        using (var r = c.ExecuteReader("SELECT id, thread_id FROM emails", transaction: tx))
            while (r.Read()) old[r.GetInt64(0)] = r.IsDBNull(1) ? null : r.GetInt64(1);
        var oldThreads = c.Query<OldThread>("SELECT id, analysis_status, problem_context FROM threads", transaction: tx)
            .ToDictionary(t => t.Id);
        var retired = c.Query<long>("SELECT old_id FROM thread_merges", transaction: tx).ToHashSet();
        var usedIds = new HashSet<long>(oldThreads.Keys);
        foreach (var v in old.Values) if (v is { } t) usedIds.Add(t);
        usedIds.UnionWith(retired);
        long seq = Math.Max(usedIds.Count == 0 ? 0 : usedIds.Max(),
                            long.TryParse(c.ExecuteScalar<string?>("SELECT value FROM settings WHERE key='thread_seq'", transaction: tx), out var s) ? s : 0);

        // Largest conversations choose first, so a split leaves the old id with the bigger part.
        var components = emailToComponent.GroupBy(kv => kv.Value, kv => kv.Key)
            .Select(g => (Key: g.Key, Members: g.ToList()))
            .OrderByDescending(x => x.Members.Count).ThenBy(x => x.Key)
            .ToList();
        var taken = new HashSet<long>();
        var assigned = new Dictionary<long, long>();          // email → final thread id
        var merges = new List<(long OldId, long NewId)>();
        var changedThreads = new HashSet<long>();
        foreach (var (key, members) in components)
        {
            var candidates = members.Select(m => old.GetValueOrDefault(m)).OfType<long>()
                .GroupBy(t => t).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Select(g => g.Key).ToList();
            long id;
            var inherit = candidates.Where(t => !taken.Contains(t)).Cast<long?>().FirstOrDefault();
            if (inherit is { } inh) id = inh;
            else if (!usedIds.Contains(key) && !taken.Contains(key)) id = key;
            else id = ++seq;
            taken.Add(id);
            usedIds.Add(id);
            seq = Math.Max(seq, id);
            foreach (var m in members)
            {
                assigned[m] = id;
                if (old.GetValueOrDefault(m) != id) changedThreads.Add(id);
            }
            foreach (var t in candidates.Where(t => t != id)) merges.Add((t, id));
        }
        // Old ids that no conversation kept were merged into another thread: remember where they went.
        merges = merges.Where(m => !taken.Contains(m.OldId)).DistinctBy(m => m.OldId).ToList();
        foreach (var (oldId, _) in merges) changedThreads.Add(oldId);

        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = (SqliteTransaction)tx;
            cmd.CommandText = "UPDATE emails SET thread_id=$t WHERE id=$id";
            var pt = cmd.Parameters.Add("$t", SqliteType.Integer);
            var pid = cmd.Parameters.Add("$id", SqliteType.Integer);
            foreach (var (emailId, threadId) in assigned)
            {
                if (old.GetValueOrDefault(emailId) == threadId) continue;
                pt.Value = threadId; pid.Value = emailId;
                cmd.ExecuteNonQuery();
            }
        }
        c.Execute("INSERT OR REPLACE INTO thread_merges(old_id,new_id,merged_utc) VALUES(@OldId,@NewId,@now)",
            merges.Select(m => new { m.OldId, m.NewId, now }), tx);
        c.Execute("INSERT INTO settings(key,value) VALUES('thread_seq',@seq) ON CONFLICT(key) DO UPDATE SET value=excluded.value",
            new { seq = seq.ToString(System.Globalization.CultureInfo.InvariantCulture) }, tx);

        // Aggregates count live (not purged) emails; threads with none left are dropped.
        c.Execute("""
            INSERT INTO threads(id, subject, first_sent_utc, last_sent_utc, email_count)
            SELECT thread_id, (SELECT e2.subject FROM emails e2 WHERE e2.thread_id=e.thread_id AND e2.purged=0
                               ORDER BY e2.sent_utc, e2.id LIMIT 1),
                   MIN(sent_utc), MAX(sent_utc), COUNT(*)
            FROM emails e WHERE thread_id IS NOT NULL AND purged=0 GROUP BY thread_id
            ON CONFLICT(id) DO UPDATE SET subject=excluded.subject, first_sent_utc=excluded.first_sent_utc,
               last_sent_utc=excluded.last_sent_utc, email_count=excluded.email_count
            """, transaction: tx);
        c.Execute("DELETE FROM threads WHERE id NOT IN (SELECT DISTINCT thread_id FROM emails WHERE thread_id IS NOT NULL AND purged=0)",
            transaction: tx);
        // only rows whose thread really changed: rewriting every row (rationale included) bloats the WAL on a large store
        c.Execute("""
            UPDATE assessments SET thread_id=(SELECT thread_id FROM emails WHERE emails.id=assessments.email_id)
            WHERE thread_id IS NOT (SELECT thread_id FROM emails WHERE emails.id=assessments.email_id)
            """, transaction: tx);
        MoveThreadKeyedData(c, tx, merges);

        foreach (var id in changedThreads)
        {
            var unassessed = c.ExecuteScalar<long>("""
                SELECT COUNT(*) FROM emails e WHERE e.thread_id=@id AND e.purged=0
                  AND NOT EXISTS (SELECT 1 FROM assessments a WHERE a.email_id=e.id AND a.source<>'stale')
                """, new { id }, tx);
            var prev = oldThreads.GetValueOrDefault(id);
            var hasSummary = prev?.ProblemContext is not null;
            if (prev?.AnalysisStatus == (int)AnalysisStatus.Leased) continue;   // SaveAnalysis re-checks coverage
            int? status =
                unassessed == 0 ? (hasSummary ? null : (int)AnalysisStatus.Pending)   // nothing new: keep the analysis
                : hasSummary ? (int)AnalysisStatus.NeedsUpdate                         // analyse only the new emails
                : (int)AnalysisStatus.Pending;
            if (status is { } st)
                c.Execute("UPDATE threads SET analysis_status=@st, analysis_error=NULL WHERE id=@id", new { st, id }, tx);
        }
        tx.Commit();
    }

    /// <summary>
    /// Keeps thread-keyed data consistent after a rebuild. Legal holds and manual service lines follow a merged thread to its
    /// new id (a hold on "the whole thread" then also covers the emails that joined it); email holds track their email's
    /// thread. Derived data of threads that no longer exist (insight, facts, topics, AI/rule service lines, vectors) is
    /// dropped: the merged thread is analysed again and gets its own.
    /// </summary>
    private static void MoveThreadKeyedData(IDbConnection c, IDbTransaction tx, IReadOnlyList<(long OldId, long NewId)> moves)
    {
        var merges = moves.Select(m => new { m.OldId, m.NewId }).ToList();
        // both threads in the same hold: the entry of the thread that stays is enough (unique per hold and thread)
        c.Execute("""
            UPDATE OR IGNORE hold_items SET thread_id=@NewId WHERE kind='thread' AND thread_id=@OldId;
            DELETE FROM hold_items WHERE kind='thread' AND thread_id=@OldId;
            """, merges, tx);
        c.Execute("""
            INSERT OR IGNORE INTO thread_service_lines(thread_id, service_line, source)
            SELECT @NewId, service_line, source FROM thread_service_lines WHERE thread_id=@OldId AND source='manual'
            """, merges, tx);
        c.Execute("""
            UPDATE hold_items SET thread_id=(SELECT thread_id FROM emails WHERE emails.id=hold_items.email_id)
            WHERE kind='email' AND thread_id IS NOT (SELECT thread_id FROM emails WHERE emails.id=hold_items.email_id)
            """, transaction: tx);
        c.Execute($"""
            DELETE FROM thread_insights WHERE thread_id NOT IN (SELECT id FROM threads);
            DELETE FROM thread_facts WHERE thread_id NOT IN (SELECT id FROM threads);
            DELETE FROM thread_topics WHERE thread_id NOT IN (SELECT id FROM threads);
            DELETE FROM thread_service_lines WHERE thread_id NOT IN (SELECT id FROM threads);
            DELETE FROM embeddings WHERE kind='{Semantic.SemanticService.Kind}' AND ref_id NOT IN (SELECT id FROM threads);
            """, transaction: tx);
    }
}
