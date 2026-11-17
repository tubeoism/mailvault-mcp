using System.Data;
using Dapper;
using Microsoft.Data.Sqlite;
using MailVault.Core.Domain;

namespace MailVault.Core.Data;

public sealed class SourceInfo
{
    public long Id { get; set; }
    public string Path { get; set; } = "";
    public long SizeBytes { get; set; }
    public DateTime ModifiedUtc { get; set; }
    public string Status { get; set; } = "";
    public long TotalItems { get; set; }
    public long ProcessedItems { get; set; }
    public long SkippedItems { get; set; }
    public long DuplicateItems { get; set; }
    public long ErrorItems { get; set; }
    public string? LastError { get; set; }
}

/// <summary>Something read from a source that is not (yet) stored: a folder or message that failed, or a missing .eml.</summary>
public sealed class IngestIssue
{
    public long Id { get; set; }
    public long SourceId { get; set; }
    public string SourcePath { get; set; } = "";
    public string FolderPath { get; set; } = "";
    public string SourceKey { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Message { get; set; } = "";
    public int Attempts { get; set; }
    public DateTime FirstUtc { get; set; }
    public DateTime LastUtc { get; set; }
}

public sealed class PipelineStats
{
    public long Sources { get; set; }
    public long SourcesDone { get; set; }
    public long Emails { get; set; }
    public long Occurrences { get; set; }
    public long Duplicates { get; set; }
    public long Skipped { get; set; }
    public long Errors { get; set; }
    public long Threads { get; set; }
    public long ThreadsAnalyzed { get; set; }
    public long ThreadsPending { get; set; }
    public long ThreadsFailed { get; set; }
    public long Keep { get; set; }
    public long Delete { get; set; }
    public long Client { get; set; }
    public long Project { get; set; }
    public long Internal { get; set; }
}

public sealed class ThreadListItem
{
    public long Id { get; set; }
    public string Subject { get; set; } = "";
    public ThreadGroup Group { get; set; }
    public string EntityName { get; set; } = "";
    public DateTime? FirstSentUtc { get; set; }
    public DateTime? LastSentUtc { get; set; }
    public int EmailCount { get; set; }
    public AnalysisStatus AnalysisStatus { get; set; }
    public int? MaxScore { get; set; }
    public int KeepCount { get; set; }
    public int DeleteCount { get; set; }
}

public sealed record EmailWithAssessment(EmailRecord Email, EmailAssessment? Assessment);

public sealed class Repository
{
    static Repository()
    {
        DefaultTypeMap.MatchNamesWithUnderscores = true;
        SqlMapper.RemoveTypeMap(typeof(DateTime));
        SqlMapper.RemoveTypeMap(typeof(DateTime?));
        SqlMapper.AddTypeHandler(new DateTimeHandler());
    }

    public StateDatabase Db { get; }
    public Repository(StateDatabase db) => Db = db;

    // ------------------------------------------------------------------ settings
    public string? GetSetting(string key)
    {
        using var c = Db.Open();
        return c.ExecuteScalar<string?>("SELECT value FROM settings WHERE key=@key", new { key });
    }

    public void SetSetting(string key, string? value)
    {
        using var c = Db.Open();
        c.Execute("INSERT INTO settings(key,value) VALUES(@key,@value) ON CONFLICT(key) DO UPDATE SET value=excluded.value",
            new { key, value });
    }

    // ------------------------------------------------------------------ rules
    public RuleSet LoadRules()
    {
        using var c = Db.Open();
        return new RuleSet
        {
            InternalDomains = c.Query<InternalDomainRule>("SELECT * FROM internal_domains ORDER BY id").ToList(),
            ClientDomains = c.Query<ClientDomainRule>("SELECT * FROM client_domains ORDER BY id").ToList(),
            Projects = c.Query<ProjectRule>("SELECT * FROM project_rules ORDER BY id").ToList(),
            InternalTopics = c.Query<InternalTopicRule>("SELECT * FROM internal_topics ORDER BY id").ToList(),
            Neutral = c.Query<NeutralParticipantRule>("SELECT * FROM neutral_participants ORDER BY id").ToList(),
        };
    }

    public void SaveRules(RuleSet rules)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        c.Execute("DELETE FROM internal_domains; DELETE FROM client_domains; DELETE FROM project_rules; DELETE FROM internal_topics; DELETE FROM neutral_participants;", transaction: tx);
        c.Execute("INSERT INTO neutral_participants(pattern,note) VALUES(@Pattern,@Note)",
            rules.Neutral.Where(r => !string.IsNullOrWhiteSpace(r.Pattern)), tx);
        c.Execute("INSERT INTO internal_domains(domain) VALUES(@Domain)",
            rules.InternalDomains.Where(r => !string.IsNullOrWhiteSpace(r.Domain)), tx);
        c.Execute("INSERT INTO client_domains(domain,client_name) VALUES(@Domain,@ClientName)",
            rules.ClientDomains.Where(r => !string.IsNullOrWhiteSpace(r.Domain)), tx);
        c.Execute("INSERT INTO project_rules(project_name,pattern,is_regex,client_name) VALUES(@ProjectName,@Pattern,@IsRegex,@ClientName)",
            rules.Projects.Where(r => !string.IsNullOrWhiteSpace(r.ProjectName)), tx);
        c.Execute("INSERT INTO internal_topics(topic,keywords,folder_keywords) VALUES(@Topic,@Keywords,@FolderKeywords)",
            rules.InternalTopics.Where(r => !string.IsNullOrWhiteSpace(r.Topic)), tx);
        tx.Commit();
    }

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
            SELECT id, path, size_bytes, status, total_items, processed_items, skipped_items, duplicate_items, error_items, last_error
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

    private static void UpsertIssue(IDbConnection c, IDbTransaction tx, long sourceId, string folderPath, string sourceKey,
        string kind, string message, DateTime now) =>
        c.Execute("""
            INSERT INTO ingest_issues(source_id,folder_path,source_key,kind,message,first_utc,last_utc)
            VALUES(@sourceId,@folderPath,@sourceKey,@kind,@message,@now,@now)
            ON CONFLICT(source_id,folder_path,source_key,kind) DO UPDATE SET message=excluded.message,
              attempts=attempts+1, last_utc=excluded.last_utc, resolved_utc=NULL
            """, new { sourceId, folderPath, sourceKey, kind, message, now }, tx);

    // ------------------------------------------------------------------ ingestion batch
    /// <summary>An email to store. <see cref="WriteEml"/> writes the .eml to the given relative path; false = failed.</summary>
    public sealed record IngestItem(EmailRecord Email, string SourceKey, string FolderPath, Func<string, bool>? WriteEml);
    public sealed record SkippedItem(string SourceKey, string? MessageClass);
    public sealed record FailedItem(string SourceKey, string Error);
    public sealed record BatchResult(int New, int Duplicates);

    /// <summary>
    /// Records a batch of one folder atomically: new emails, duplicates (same content hash → only an occurrence),
    /// non-email items and read errors. Items read successfully resolve their earlier issues.
    /// </summary>
    public BatchResult IngestBatch(long sourceId, string folderPath, IReadOnlyList<IngestItem> items,
        IReadOnlyList<SkippedItem>? skipped = null, IReadOnlyList<FailedItem>? errors = null) =>
        SqliteBusy.Retry(() => IngestBatchCore(sourceId, folderPath, items, skipped ?? [], errors ?? []));

    private sealed class ExistingEmail
    {
        public long Id { get; set; }
        public string? EmlPath { get; set; }
        public long Purged { get; set; }
    }

    private BatchResult IngestBatchCore(long sourceId, string folderPath, IReadOnlyList<IngestItem> items,
        IReadOnlyList<SkippedItem> skipped, IReadOnlyList<FailedItem> errors)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        var now = DateTime.UtcNow;
        int added = 0, dups = 0;
        foreach (var it in items)
        {
            var e = it.Email;
            var existing = c.QuerySingleOrDefault<ExistingEmail>(
                "SELECT id, eml_path, purged FROM emails WHERE content_hash=@ContentHash", e, tx);
            long id;
            bool emlOk = true;
            if (existing is not null)
            {
                id = existing.Id; dups++;
                // Heal a missing .eml (an earlier write failed) from this copy. Purged emails stay purged.
                if (existing.Purged == 0 && existing.EmlPath is null && it.WriteEml is not null && e.EmlPath is not null)
                {
                    emlOk = it.WriteEml(e.EmlPath);
                    if (emlOk) c.Execute("UPDATE emails SET eml_path=@p WHERE id=@id", new { p = e.EmlPath, id }, tx);
                }
            }
            else
            {
                id = c.ExecuteScalar<long>("""
                    INSERT INTO emails(content_hash,message_id,in_reply_to,"references",conversation_topic,conversation_root,
                      sender_name,sender_address,to_list,cc_list,bcc_list,subject,normalized_subject,sent_utc,folder_path,
                      attachment_names,attachment_count,body_text,body_delta,eml_path,text_len)
                    VALUES(@ContentHash,@MessageId,@InReplyTo,@References,@ConversationTopic,@ConversationRoot,
                      @SenderName,@SenderAddress,@ToList,@CcList,@BccList,@Subject,@NormalizedSubject,@SentUtc,@FolderPath,
                      @AttachmentNames,@AttachmentCount,@BodyText,@BodyDelta,@EmlPath,@TextLen)
                    RETURNING id
                    """, e, tx);
                added++;
                if (it.WriteEml is not null && e.EmlPath is not null)
                {
                    emlOk = it.WriteEml(e.EmlPath);
                    if (!emlOk) c.Execute("UPDATE emails SET eml_path=NULL WHERE id=@id", new { id }, tx);
                }
            }
            c.Execute("""
                INSERT OR IGNORE INTO email_occurrences(email_id,source_id,source_key,folder_path)
                VALUES(@id,@sourceId,@SourceKey,@FolderPath)
                """, new { id, sourceId, it.SourceKey, it.FolderPath }, tx);
            c.Execute("""
                UPDATE ingest_issues SET resolved_utc=@now
                WHERE source_id=@sourceId AND folder_path=@folderPath AND source_key=@SourceKey AND resolved_utc IS NULL
                  AND (kind='message' OR (kind='eml' AND @emlOk))
                """, new { sourceId, folderPath, it.SourceKey, now, emlOk }, tx);
            if (!emlOk)
                UpsertIssue(c, tx, sourceId, folderPath, it.SourceKey, "eml", ".eml could not be written (see ingest log)", now);
        }
        c.Execute("""
            INSERT OR IGNORE INTO source_skips(source_id,source_key,folder_path,message_class)
            VALUES(@sourceId,@SourceKey,@folderPath,@MessageClass)
            """, skipped.Select(s => new { sourceId, s.SourceKey, folderPath, s.MessageClass }), tx);
        c.Execute("""
            UPDATE ingest_issues SET resolved_utc=@now
            WHERE source_id=@sourceId AND folder_path=@folderPath AND source_key=@SourceKey AND kind='message' AND resolved_utc IS NULL
            """, skipped.Select(s => new { sourceId, folderPath, s.SourceKey, now }), tx);
        foreach (var f in errors)
            UpsertIssue(c, tx, sourceId, folderPath, f.SourceKey, "message", f.Error, now);
        c.Execute("""
            UPDATE sources SET processed_items=processed_items+@n, duplicate_items=duplicate_items+@dups,
              skipped_items=skipped_items+@skipped, error_items=error_items+@errors WHERE id=@sourceId
            """, new { n = items.Count + skipped.Count + errors.Count, dups, skipped = skipped.Count, errors = errors.Count, sourceId }, tx);
        tx.Commit();
        return new BatchResult(added, dups);
    }

    /// <summary>
    /// Fills missing sender addresses (Exchange-only senders, typically the mailbox owner's Sent items) from
    /// display-name → address pairs seen elsewhere in the archive. Only unambiguous names are used.
    /// </summary>
    public int BackfillSenderAddresses()
    {
        using var c = Db.Open();
        var pairs = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        void Add(string? name, string? addr)
        {
            var n = NormalizeDisplayName(name);
            if (n.Length < 3 || !AddressParser.IsSmtp(addr)) return;
            if (!pairs.TryGetValue(n, out var set)) pairs[n] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            set.Add(addr!.Trim().ToLowerInvariant());
        }
        foreach (var e in c.Query<EmailRecord>("SELECT sender_name, sender_address, to_list, cc_list FROM emails WHERE purged=0", buffered: false))
        {
            Add(e.SenderName, e.SenderAddress);
            foreach (var (n, a) in ParseNamedAddresses(e.ToList).Concat(ParseNamedAddresses(e.CcList))) Add(n, a);
        }
        var missing = c.Query<EmailRecord>("SELECT id, sender_name FROM emails WHERE sender_address IS NULL AND purged=0").ToList();
        var updates = missing
            .Select(e => (e.Id, Set: pairs.GetValueOrDefault(NormalizeDisplayName(e.SenderName))))
            .Where(x => x.Set is { Count: 1 })
            .Select(x => new { id = x.Id, addr = x.Set!.First() })
            .ToList();
        using var tx = c.BeginTransaction();
        c.Execute("UPDATE emails SET sender_address=@addr WHERE id=@id", updates, tx);
        tx.Commit();
        return updates.Count;
    }

    internal static string NormalizeDisplayName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var n = System.Text.RegularExpressions.Regex.Replace(Text.TextNormalizer.Nfc(name), @"\([^)]*\)|\[[^\]]*\]|[""']", " ");
        return System.Text.RegularExpressions.Regex.Replace(n, @"\s+", " ").Trim().ToLowerInvariant();
    }

    internal static IEnumerable<(string Name, string Address)> ParseNamedAddresses(string? list)
    {
        if (string.IsNullOrWhiteSpace(list)) yield break;
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(list, @"([^;<>]+?)\s*<([^<>\s]+@[^<>\s]+)>"))
            yield return (m.Groups[1].Value.Trim(), m.Groups[2].Value);
    }

    // ------------------------------------------------------------------ threading
    public IEnumerable<EmailRecord> StreamEmailHeaders(IDbConnection c) =>
        c.Query<EmailRecord>("""
            SELECT id, message_id, in_reply_to, "references", conversation_root, subject, normalized_subject, sent_utc,
                   sender_address, to_list, cc_list, bcc_list, thread_id
            FROM emails WHERE purged=0
            """, buffered: false);

    /// <summary>
    /// Persists thread assignment. Threads whose membership is unchanged keep their classification and analysis;
    /// changed threads are reset to Pending so they are re-analysed.
    /// </summary>
    public void ApplyThreads(IReadOnlyDictionary<long, long> emailToThread) =>
        SqliteBusy.Retry(() => ApplyThreadsCore(emailToThread));

    private void ApplyThreadsCore(IReadOnlyDictionary<long, long> emailToThread)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        var old = new Dictionary<long, long?>();
        using (var r = c.ExecuteReader("SELECT id, thread_id FROM emails WHERE purged=0", transaction: tx))
            while (r.Read()) old[r.GetInt64(0)] = r.IsDBNull(1) ? null : r.GetInt64(1);
        var changedThreads = new HashSet<long>();
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = (SqliteTransaction)tx;
            cmd.CommandText = "UPDATE emails SET thread_id=$t WHERE id=$id";
            var pt = cmd.Parameters.Add("$t", SqliteType.Integer);
            var pid = cmd.Parameters.Add("$id", SqliteType.Integer);
            foreach (var (emailId, threadId) in emailToThread)
            {
                if (old.TryGetValue(emailId, out var prev) && prev == threadId) continue;
                if (prev is { } p) changedThreads.Add(p);
                changedThreads.Add(threadId);
                pt.Value = threadId; pid.Value = emailId;
                cmd.ExecuteNonQuery();
            }
        }
        // Rebuild aggregates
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
        if (changedThreads.Count > 0)
        {
            c.Execute("""
                UPDATE threads SET analysis_status=0, problem_context=NULL, professional_exchange_json=NULL,
                  analysis_model=NULL, analysis_error=NULL, lease_until_utc=NULL, lease_owner=NULL WHERE id=@id
                """, changedThreads.Select(id => new { id }), tx);
            c.Execute("DELETE FROM assessments WHERE thread_id=@id AND override_disposition IS NULL",
                changedThreads.Select(id => new { id }), tx);
            c.Execute("UPDATE assessments SET thread_id=(SELECT thread_id FROM emails WHERE emails.id=assessments.email_id)", transaction: tx);
        }
        tx.Commit();
    }

    // ------------------------------------------------------------------ classification
    public IReadOnlyList<long> GetThreadIds()
    {
        using var c = Db.Open();
        return c.Query<long>("SELECT id FROM threads ORDER BY id").ToList();
    }

    public IReadOnlyList<EmailRecord> GetThreadEmails(long threadId, IDbConnection? conn = null)
    {
        var c = conn ?? Db.Open();
        try
        {
            return c.Query<EmailRecord>("SELECT * FROM emails WHERE thread_id=@threadId AND purged=0 ORDER BY sent_utc, id",
                new { threadId }).ToList();
        }
        finally { if (conn is null) c.Dispose(); }
    }

    public void UpdateClassifications(IEnumerable<(long ThreadId, Classification.ClassificationResult R)> results) =>
        UpdateClassificationsRetry(results.ToList());

    private void UpdateClassificationsRetry(IReadOnlyList<(long ThreadId, Classification.ClassificationResult R)> results) =>
        SqliteBusy.Retry(() => UpdateClassificationsCore(results));

    private void UpdateClassificationsCore(IEnumerable<(long ThreadId, Classification.ClassificationResult R)> results)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        c.Execute("""UPDATE threads SET "group"=@Group, client_name=@ClientName, project_name=@ProjectName, internal_topic=@InternalTopic WHERE id=@ThreadId""",
            results.Select(x => new { x.ThreadId, Group = (int)x.R.Group, x.R.ClientName, x.R.ProjectName, x.R.InternalTopic }), tx);
        tx.Commit();
    }

    // ------------------------------------------------------------------ analysis
    public ThreadRecord? GetThread(long id, IDbConnection? conn = null)
    {
        var c = conn ?? Db.Open();
        try { return c.QuerySingleOrDefault<ThreadRecord>("SELECT * FROM threads WHERE id=@id", new { id }); }
        finally { if (conn is null) c.Dispose(); }
    }

    /// <summary>Atomically leases up to <paramref name="count"/> pending threads (expired leases are reclaimed).</summary>
    public IReadOnlyList<long> ClaimThreads(int count, string owner, TimeSpan lease, ThreadGroup? group = null, int maxEmails = int.MaxValue) =>
        SqliteBusy.Retry(() => ClaimThreadsCore(count, owner, lease, group, maxEmails));

    private IReadOnlyList<long> ClaimThreadsCore(int count, string owner, TimeSpan lease, ThreadGroup? group, int maxEmails)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction(deferred: false);
        var now = DateTime.UtcNow;
        var ids = c.Query<long>("""
            SELECT id FROM threads
            WHERE (analysis_status=0 OR (analysis_status=1 AND lease_until_utc < @now))
              AND "group" <> 0 AND (@g IS NULL OR "group"=@g) AND email_count <= @maxEmails
            ORDER BY "group", last_sent_utc DESC, id LIMIT @count
            """, new { now, g = (int?)group, count, maxEmails }, tx).ToList();
        c.Execute("UPDATE threads SET analysis_status=1, lease_until_utc=@until, lease_owner=@owner WHERE id=@id",
            ids.Select(id => new { id, until = now + lease, owner }), tx);
        tx.Commit();
        return ids;
    }

    public void ReleaseThreads(IEnumerable<long> ids) =>
        SqliteBusy.Retry(() => ReleaseThreadsCore(ids));

    private void ReleaseThreadsCore(IEnumerable<long> ids)
    {
        using var c = Db.Open();
        c.Execute("UPDATE threads SET analysis_status=0, lease_until_utc=NULL, lease_owner=NULL WHERE id=@id AND analysis_status=1",
            ids.Select(id => new { id }));
    }

    public void ReleaseAllLeases()
    {
        using var c = Db.Open();
        c.Execute("UPDATE threads SET analysis_status=0, lease_until_utc=NULL, lease_owner=NULL WHERE analysis_status=1");
    }

    public void SaveAnalysis(long threadId, string problemContext, string professionalExchangeJson, string model,
        IEnumerable<EmailAssessment> assessments, long? inputTokens = null, long? outputTokens = null) =>
        SqliteBusy.Retry(() => SaveAnalysisCore(threadId, problemContext, professionalExchangeJson, model, assessments, inputTokens, outputTokens));

    private void SaveAnalysisCore(long threadId, string problemContext, string professionalExchangeJson, string model,
        IEnumerable<EmailAssessment> assessments, long? inputTokens, long? outputTokens)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        c.Execute("""
            UPDATE threads SET analysis_status=2, problem_context=@problemContext, professional_exchange_json=@professionalExchangeJson,
              analysis_model=@model, analysis_error=NULL, lease_until_utc=NULL, lease_owner=NULL,
              input_tokens=@inputTokens, output_tokens=@outputTokens, analyzed_utc=@now
            WHERE id=@threadId
            """, new { threadId, problemContext, professionalExchangeJson, model, inputTokens, outputTokens, now = DateTime.UtcNow }, tx);
        c.Execute("""
            INSERT INTO assessments(email_id,thread_id,retention_score,ai_disposition,rationale)
            VALUES(@EmailId,@threadId,@RetentionScore,@AiDisposition,@Rationale)
            ON CONFLICT(email_id) DO UPDATE SET thread_id=excluded.thread_id, retention_score=excluded.retention_score,
              ai_disposition=excluded.ai_disposition, rationale=excluded.rationale
            """, assessments.Select(a => new { a.EmailId, threadId, a.RetentionScore, AiDisposition = (int)a.AiDisposition, a.Rationale }), tx);
        tx.Commit();
    }

    public void MarkAnalysisFailed(long threadId, string error) =>
        SqliteBusy.Retry(() => MarkAnalysisFailedCore(threadId, error));

    private void MarkAnalysisFailedCore(long threadId, string error)
    {
        using var c = Db.Open();
        c.Execute("UPDATE threads SET analysis_status=3, analysis_error=@error, lease_until_utc=NULL, lease_owner=NULL WHERE id=@threadId",
            new { threadId, error });
    }

    public void ResetFailed()
    {
        using var c = Db.Open();
        c.Execute("UPDATE threads SET analysis_status=0, analysis_error=NULL WHERE analysis_status=3");
    }

    /// <summary>Recomputes AI dispositions from scores for a new threshold (overrides untouched).</summary>
    public void ApplyThreshold(int threshold)
    {
        using var c = Db.Open();
        c.Execute("UPDATE assessments SET ai_disposition = CASE WHEN retention_score >= @threshold THEN 0 ELSE 1 END", new { threshold });
    }

    // ------------------------------------------------------------------ review
    public IReadOnlyList<ThreadListItem> QueryThreads(string? search = null, ThreadGroup? group = null, int limit = 5000)
    {
        using var c = Db.Open();
        var like = string.IsNullOrWhiteSpace(search) ? null : "%" + search.Trim() + "%";
        return c.Query<ThreadListItem>("""
            SELECT t.id, t.subject, t."group" AS "Group",
                   CASE t."group" WHEN 1 THEN COALESCE(t.client_name,'') WHEN 2 THEN COALESCE(t.project_name,'')
                                  ELSE COALESCE(t.internal_topic,'General Internal') END AS entity_name,
                   t.first_sent_utc, t.last_sent_utc, t.email_count, t.analysis_status,
                   (SELECT MAX(retention_score) FROM assessments a WHERE a.thread_id=t.id) AS max_score,
                   (SELECT COUNT(*) FROM assessments a WHERE a.thread_id=t.id AND COALESCE(a.override_disposition,a.ai_disposition)=0) AS keep_count,
                   (SELECT COUNT(*) FROM assessments a WHERE a.thread_id=t.id AND COALESCE(a.override_disposition,a.ai_disposition)=1) AS delete_count
            FROM threads t
            WHERE (@g IS NULL OR t."group"=@g)
              AND (@like IS NULL OR t.subject LIKE @like OR t.client_name LIKE @like OR t.project_name LIKE @like
                   OR t.internal_topic LIKE @like OR t.problem_context LIKE @like)
            ORDER BY t."group", entity_name, t.last_sent_utc DESC
            LIMIT @limit
            """, new { g = (int?)group, like, limit }).ToList();
    }

    public IReadOnlyList<EmailWithAssessment> GetThreadEmailsWithAssessments(long threadId)
    {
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

    public void SetOverride(long emailId, Disposition? disposition) =>
        SqliteBusy.Retry(() => SetOverrideCore(emailId, disposition));

    private void SetOverrideCore(long emailId, Disposition? disposition)
    {
        using var c = Db.Open();
        c.Execute("UPDATE assessments SET override_disposition=@d, override_utc=@now WHERE email_id=@emailId",
            new { emailId, d = (int?)disposition, now = disposition is null ? (DateTime?)null : DateTime.UtcNow });
    }

    public PipelineStats GetStats()
    {
        using var c = Db.Open();
        return c.QuerySingle<PipelineStats>("""
            SELECT
              (SELECT COUNT(*) FROM sources) AS sources,
              (SELECT COUNT(*) FROM sources WHERE status='done') AS sources_done,
              (SELECT COUNT(*) FROM emails WHERE purged=0) AS emails,
              (SELECT COUNT(*) FROM email_occurrences) AS occurrences,
              (SELECT COALESCE(SUM(duplicate_items),0) FROM sources) AS duplicates,
              (SELECT COALESCE(SUM(skipped_items),0) FROM sources) AS skipped,
              (SELECT COALESCE(SUM(error_items),0) FROM sources) AS errors,
              (SELECT COUNT(*) FROM threads) AS threads,
              (SELECT COUNT(*) FROM threads WHERE analysis_status=2) AS threads_analyzed,
              (SELECT COUNT(*) FROM threads WHERE analysis_status IN (0,1)) AS threads_pending,
              (SELECT COUNT(*) FROM threads WHERE analysis_status=3) AS threads_failed,
              (SELECT COUNT(*) FROM assessments WHERE COALESCE(override_disposition,ai_disposition)=0) AS keep,
              (SELECT COUNT(*) FROM assessments WHERE COALESCE(override_disposition,ai_disposition)=1) AS "delete",
              (SELECT COUNT(*) FROM threads WHERE "group"=1) AS client,
              (SELECT COUNT(*) FROM threads WHERE "group"=2) AS project,
              (SELECT COUNT(*) FROM threads WHERE "group"=3) AS internal
            """);
    }

    /// <summary>Aggregate character counts of pending threads (for token/cost estimation).</summary>
    public (long Threads, long Emails, long Chars) GetPendingVolume(ThreadGroup? group = null)
    {
        using var c = Db.Open();
        using var r = c.ExecuteReader("""
            SELECT COUNT(DISTINCT t.id), COUNT(e.id), COALESCE(SUM(e.text_len + 80),0)
            FROM threads t JOIN emails e ON e.thread_id=t.id AND e.purged=0
            WHERE t.analysis_status IN (0,1,3) AND t."group"<>0 AND (@g IS NULL OR t."group"=@g)
            """, new { g = (int?)group });
        r.Read();
        return (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2));
    }

    // ------------------------------------------------------------------ export / purge
    public IEnumerable<ThreadRecord> StreamThreads(IDbConnection c) =>
        c.Query<ThreadRecord>("SELECT * FROM threads ORDER BY \"group\", id", buffered: false);

    public IReadOnlyList<(long Id, string? EmlPath)> GetDeletedEmails()
    {
        using var c = Db.Open();
        return c.Query<EmailRecord>("""
            SELECT e.id, e.eml_path FROM emails e JOIN assessments a ON a.email_id=e.id
            WHERE e.purged=0 AND COALESCE(a.override_disposition,a.ai_disposition)=1
            """).Select(x => (x.Id, x.EmlPath)).ToList();
    }

    public void MarkPurged(IEnumerable<long> emailIds) =>
        SqliteBusy.Retry(() => MarkPurgedCore(emailIds));

    private void MarkPurgedCore(IEnumerable<long> emailIds)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        c.Execute("UPDATE emails SET purged=1, body_text='', eml_path=NULL WHERE id=@id", emailIds.Select(id => new { id }), tx);
        tx.Commit();
    }

    private sealed class DateTimeHandler : SqlMapper.TypeHandler<DateTime>
    {
        public override void SetValue(IDbDataParameter parameter, DateTime value)
        {
            parameter.DbType = DbType.String;
            parameter.Value = (value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value)
                .ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);
        }

        public override DateTime Parse(object value) => value switch
        {
            DateTime d => DateTime.SpecifyKind(d, DateTimeKind.Utc),
            string s => DateTime.SpecifyKind(DateTime.Parse(s, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal), DateTimeKind.Utc),
            _ => throw new InvalidCastException($"Cannot convert {value.GetType()} to DateTime"),
        };
    }
}
