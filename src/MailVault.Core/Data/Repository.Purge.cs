using System.Data;
using Dapper;
using Microsoft.Data.Sqlite;
using MailVault.Core.Domain;

namespace MailVault.Core.Data;

public sealed partial class Repository
{
    // ------------------------------------------------------------------ export / purge
    /// <summary>
    /// Emails that may be purged: effective disposition DELETE, and either a manual DELETE or a thread whose analysis is
    /// complete (an email of a thread still waiting for new emails to be scored is not purged yet).
    /// </summary>
    public IReadOnlyList<(long Id, string? EmlPath)> GetDeletedEmails()
    {
        using var c = Db.Open();
        return c.Query<EmailRecord>($"""
            SELECT e.id, e.eml_path {PurgeFrom}
            WHERE {PurgeableSql} AND NOT {HeldByAssessmentSql}
            """).Select(x => (x.Id, x.EmlPath)).ToList();
    }

    /// <summary>
    /// Emails <c>e</c> (assessment <c>a</c>, thread <c>t</c>) a purge may remove, before the legal-hold check: final decision
    /// DELETE, and either a manual DELETE or a fully analysed thread.
    /// </summary>
    public const string PurgeableSql = $"""
        e.purged=0 AND {SqlText.FinalA}=1
          AND (a.override_disposition=1 OR t.analysis_status=2)
        """;

    /// <summary>
    /// Purges one batch inside a single write transaction: re-checks every email (still purgeable, not under an open legal
    /// hold — a hold added after the preview wins), deletes its .eml through <paramref name="deleteFile"/> and marks purged
    /// only the emails whose file is really gone. A file that cannot be deleted (locked, access denied) leaves its email
    /// untouched, so a later purge retries it.
    /// </summary>
    public (int Purged, int Failed) PurgeBatch(IReadOnlyCollection<long> emailIds, Func<string?, bool> deleteFile) =>
        SqliteBusy.Retry(() =>
        {
            using var c = Db.Open();
            // the write lock before the check: a hold or a manual KEEP cannot be added between the check and the deletion
            using var tx = c.BeginTransaction(deferred: false);
            var rows = c.Query<EmailRecord>($"""
                SELECT e.id, e.eml_path FROM assessments a JOIN emails e ON e.id=a.email_id JOIN threads t ON t.id=a.thread_id
                WHERE e.id IN @emailIds AND {PurgeableSql} AND NOT {HeldByAssessmentSql}
                  AND NOT {HeldSql}   -- the last check before a file goes also reads the email's own thread
                """, new { emailIds }, tx).ToList();
            var done = new List<long>(rows.Count);
            foreach (var r in rows)
                if (deleteFile(r.EmlPath)) done.Add(r.Id);
            MarkPurgedCore(c, tx, done);
            tx.Commit();
            return (done.Count, rows.Count - done.Count);
        });

    /// <summary>True for an email <c>e</c> covered by an open legal hold (held itself, or its whole thread is held).</summary>
    /// <summary>
    /// FROM clause of the purge look-ups: the thread comes from the assessment, so the email side is answered from the
    /// covering index (purged, eml_path) and never reads email rows, whose bodies make the table over 1 GB (the preview
    /// took minutes on a real archive, longer than an AI tool waits).
    /// </summary>
    internal const string PurgeFrom =
        "FROM assessments a JOIN emails e INDEXED BY ix_emails_attach ON e.id=a.email_id JOIN threads t ON t.id=a.thread_id";

    /// <summary><see cref="HeldSql"/> for queries that take the thread from the assessment <c>a</c>.</summary>
    internal const string HeldByAssessmentSql = """
        EXISTS (SELECT 1 FROM hold_items hi JOIN holds h ON h.id = hi.hold_id
                WHERE h.released_utc IS NULL AND (hi.email_id = e.id OR (hi.kind = 'thread' AND hi.thread_id = a.thread_id)))
        """;

    public const string HeldSql = """
        EXISTS (SELECT 1 FROM hold_items hi JOIN holds h ON h.id = hi.hold_id
                WHERE h.released_utc IS NULL AND (hi.email_id = e.id OR (hi.kind = 'thread' AND hi.thread_id = e.thread_id)))
        """;

    /// <summary>DELETE emails that would otherwise be purgeable but are kept by an open legal hold.</summary>
    public int CountHeldDeletedEmails()
    {
        using var c = Db.Open();
        return c.ExecuteScalar<int>($"""
            SELECT COUNT(*) {PurgeFrom}
            WHERE {PurgeableSql} AND {HeldByAssessmentSql}
            """);
    }

    public void MarkPurged(IEnumerable<long> emailIds) =>
        SqliteBusy.Retry(() =>
        {
            using var c = Db.Open();
            using var tx = c.BeginTransaction();
            MarkPurgedCore(c, tx, emailIds.ToList());
            DeleteUnusedAttachmentTexts(c, tx);
            tx.Commit();
        });

    /// <summary>
    /// Removes extracted attachment text no email uses any more. Reads the whole table, so a purge calls it once after its
    /// last batch, not in every batch.
    /// </summary>
    public void DeleteUnusedAttachmentTexts() => SqliteBusy.Retry(() =>
    {
        using var c = Db.Open();
        DeleteUnusedAttachmentTexts(c, null);
    });

    private static void DeleteUnusedAttachmentTexts(IDbConnection c, IDbTransaction? tx) =>
        c.Execute("DELETE FROM attachment_texts WHERE id NOT IN (SELECT text_id FROM attachments WHERE text_id IS NOT NULL)", transaction: tx);

    private void MarkPurgedCore(IDbConnection c, IDbTransaction tx, IReadOnlyList<long> ids)
    {
        if (ids.Count == 0) return;
        // The headers stay (they hold the thread together); the text goes, from the search index too (trigger email_fts_au).
        c.Execute("UPDATE emails SET purged=1, body_text='', body_delta='', eml_path=NULL WHERE id=@id", ids.Select(id => new { id }), tx);
        c.Execute("DELETE FROM attachments WHERE email_id=@id; DELETE FROM attachment_scans WHERE email_id=@id;", ids.Select(id => new { id }), tx);
        Audit(c, tx, "purge", "emails", $"{ids.Min()}..{ids.Max()}", $"{ids.Count} email(s): .eml removed from the workspace store");
    }
}
