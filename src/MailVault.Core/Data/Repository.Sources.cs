using System.Data;
using Dapper;
using Microsoft.Data.Sqlite;
using MailVault.Core.Domain;

namespace MailVault.Core.Data;

public sealed partial class Repository
{
    // ------------------------------------------------------------------ sources
    public long UpsertSource(string path, long size, DateTime modifiedUtc) =>
        SqliteBusy.Retry(() => UpsertSourceCore(path, size, modifiedUtc));

    private long UpsertSourceCore(string path, long size, DateTime modifiedUtc)
    {
        using var c = Db.Open();
        var e = c.QuerySingleOrDefault<SourceInfo>(
            "SELECT id, size_bytes, modified_utc FROM sources WHERE path=@path", new { path });
        if (e is not null)
        {
            if (e.SizeBytes != size || Math.Abs((e.ModifiedUtc - modifiedUtc).TotalSeconds) > 2)
            {
                // The file changed (Outlook added/moved mail): every folder is re-read. Keys already ingested or skipped
                // are not read again, so only new items cost time.
                using var tx = c.BeginTransaction();
                c.Execute("UPDATE sources SET size_bytes=@size, modified_utc=@modifiedUtc, status='pending' WHERE id=@id",
                    new { size, modifiedUtc, id = e.Id }, tx);
                c.Execute("UPDATE source_folders SET status='stale' WHERE source_id=@id", new { id = e.Id }, tx);
                tx.Commit();
            }
            return e.Id;
        }
        return c.ExecuteScalar<long>(
            "INSERT INTO sources(path,size_bytes,modified_utc) VALUES(@path,@size,@modifiedUtc) RETURNING id",
            new { path, size, modifiedUtc });
    }

    public IReadOnlyList<SourceInfo> GetSources()
    {
        using var c = Db.Open();
        return c.Query<SourceInfo>("""
            SELECT id, path, size_bytes, modified_utc, status, total_items, processed_items, skipped_items, duplicate_items, error_items, last_error
            FROM sources ORDER BY path
            """).ToList();
    }

    public void SetSourceStatus(long id, string status, string? error = null) =>
        SqliteBusy.Retry(() => SetSourceStatusCore(id, status, error));

    private void SetSourceStatusCore(long id, string status, string? error)
    {
        using var c = Db.Open();
        c.Execute("""
            UPDATE sources SET status=@status,
              last_error = CASE WHEN @status IN ('running','done') THEN @error ELSE COALESCE(@error,last_error) END,
              started_utc = CASE WHEN @status='running' AND started_utc IS NULL THEN @now ELSE started_utc END,
              finished_utc = CASE WHEN @status IN ('done','partial','failed') THEN @now ELSE finished_utc END
            WHERE id=@id
            """, new { id, status, error, now = DateTime.UtcNow });
    }

    /// <summary>Sources left 'running' by a session that crashed or was killed go back to 'pending'.</summary>
    public int ResetInterruptedSources() => SqliteBusy.Retry(() =>
    {
        using var c = Db.Open();
        return c.Execute("UPDATE sources SET status='pending', last_error=NULL WHERE status='running'");
    });

    public void SetSourceTotal(long id, long total) =>
        SqliteBusy.Retry(() => SetSourceTotalCore(id, total));

    private void SetSourceTotalCore(long id, long total)
    {
        using var c = Db.Open();
        c.Execute("UPDATE sources SET total_items=@total WHERE id=@id", new { id, total });
    }

    /// <summary>
    /// Folders that need no reading: fully accounted for ('done') and with the same item count as when they were scanned
    /// (-1 = scanned by a version that did not record the count).
    /// </summary>
    public HashSet<string> GetDoneFolders(long sourceId, IReadOnlyDictionary<string, int>? currentCounts = null)
    {
        using var c = Db.Open();
        return c.Query<(string Path, long Count)>(
                "SELECT folder_path, pst_item_count FROM source_folders WHERE source_id=@sourceId AND status='done'", new { sourceId })
            .Where(f => currentCounts is null || f.Count < 0 || !currentCounts.TryGetValue(f.Path, out var n) || n == f.Count)
            .Select(f => f.Path)
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Items of a folder that need not be read again: ingested emails and recorded non-email items. Emails whose .eml
    /// could not be written are read again so the file can be recreated.
    /// </summary>
    public HashSet<string> GetIngestedKeys(long sourceId, string folderPath)
    {
        using var c = Db.Open();
        return c.Query<string>("""
            SELECT source_key FROM email_occurrences WHERE source_id=@sourceId AND folder_path=@folderPath
              AND source_key NOT IN (SELECT source_key FROM ingest_issues
                                     WHERE source_id=@sourceId AND folder_path=@folderPath AND kind='eml' AND resolved_utc IS NULL)
            UNION
            SELECT source_key FROM source_skips WHERE source_id=@sourceId AND folder_path=@folderPath
            """, new { sourceId, folderPath }).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Closes a folder scan. A folder is 'done' only when it was read and has no open issue; otherwise it stays
    /// 'partial'/'failed' and is read again (skipping what is already stored) on the next scan.
    /// </summary>
    public string FinishFolder(long sourceId, string folderPath, int pstItemCount, string? folderError) =>
        SqliteBusy.Retry(() => FinishFolderCore(sourceId, folderPath, pstItemCount, folderError));

    private string FinishFolderCore(long sourceId, string folderPath, int pstItemCount, string? folderError)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        var now = DateTime.UtcNow;
        if (folderError is not null)
            UpsertIssue(c, tx, sourceId, folderPath, "folder:" + folderPath, "folder", folderError, now);
        else
            c.Execute("""
                UPDATE ingest_issues SET resolved_utc=@now
                WHERE source_id=@sourceId AND folder_path=@folderPath AND kind='folder' AND resolved_utc IS NULL
                """, new { sourceId, folderPath, now }, tx);
        var open = c.ExecuteScalar<long>("""
            SELECT COUNT(*) FROM ingest_issues WHERE source_id=@sourceId AND folder_path=@folderPath AND resolved_utc IS NULL
            """, new { sourceId, folderPath }, tx);
        var status = folderError is not null ? "failed" : open > 0 ? "partial" : "done";
        var accounted = c.ExecuteScalar<long>("""
            SELECT (SELECT COUNT(*) FROM email_occurrences WHERE source_id=@sourceId AND folder_path=@folderPath)
                 + (SELECT COUNT(*) FROM source_skips WHERE source_id=@sourceId AND folder_path=@folderPath)
            """, new { sourceId, folderPath }, tx);
        c.Execute("""
            INSERT INTO source_folders(source_id,folder_path,status,item_count,pst_item_count,last_scan_utc)
            VALUES(@sourceId,@folderPath,@status,@accounted,@pstItemCount,@now)
            ON CONFLICT(source_id,folder_path) DO UPDATE SET status=excluded.status, item_count=excluded.item_count,
              pst_item_count=excluded.pst_item_count, last_scan_utc=excluded.last_scan_utc
            """, new { sourceId, folderPath, status, accounted, pstItemCount, now }, tx);
        tx.Commit();
        return status;
    }

    /// <summary>Recomputes a source's counters from the stored facts (occurrences, skips, open issues).</summary>
    public void RefreshSourceCounters(long sourceId) => SqliteBusy.Retry(() =>
    {
        using var c = Db.Open();
        c.Execute("""
            UPDATE sources SET
              skipped_items = (SELECT COUNT(*) FROM source_skips WHERE source_id=@sourceId),
              error_items = (SELECT COUNT(*) FROM ingest_issues WHERE source_id=@sourceId AND resolved_utc IS NULL),
              processed_items = (SELECT COUNT(*) FROM email_occurrences WHERE source_id=@sourceId)
                              + (SELECT COUNT(*) FROM source_skips WHERE source_id=@sourceId)
                              + (SELECT COUNT(*) FROM ingest_issues WHERE source_id=@sourceId AND kind='message' AND resolved_utc IS NULL)
            WHERE id=@sourceId
            """, new { sourceId });
    });

    public IReadOnlyList<IngestIssue> GetOpenIssues(long? sourceId = null)
    {
        using var c = Db.Open();
        return c.Query<IngestIssue>("""
            SELECT i.id, i.source_id, s.path AS source_path, i.folder_path, i.source_key, i.kind, i.message, i.attempts,
                   i.first_utc, i.last_utc
            FROM ingest_issues i JOIN sources s ON s.id=i.source_id
            WHERE i.resolved_utc IS NULL AND (@sourceId IS NULL OR i.source_id=@sourceId)
            ORDER BY s.path, i.folder_path, i.source_key
            """, new { sourceId }).ToList();
    }

    internal static void UpsertIssue(IDbConnection c, IDbTransaction tx, long sourceId, string folderPath, string sourceKey,
        string kind, string message, DateTime now) =>
        c.Execute("""
            INSERT INTO ingest_issues(source_id,folder_path,source_key,kind,message,first_utc,last_utc)
            VALUES(@sourceId,@folderPath,@sourceKey,@kind,@message,@now,@now)
            ON CONFLICT(source_id,folder_path,source_key,kind) DO UPDATE SET message=excluded.message,
              attempts=attempts+1, last_utc=excluded.last_utc, resolved_utc=NULL
            """, new { sourceId, folderPath, sourceKey, kind, message, now }, tx);
}
