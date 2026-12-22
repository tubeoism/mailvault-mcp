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
    /// <summary>File size in GB (for display).</summary>
    public double SizeGb => SizeBytes / 1_073_741_824.0;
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
    /// <summary>Analysed threads that gained emails; only the new emails are sent to the AI.</summary>
    public long ThreadsNeedingUpdate { get; set; }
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

/// <summary>Filter of the review list. Label lists match exactly (any of them); "Unlabeled" adds threads without that label.</summary>
public sealed record ThreadQuery(
    string? Search = null, ThreadGroup? Group = null,
    IReadOnlyList<string>? Clients = null, bool ClientUnlabeled = false,
    IReadOnlyList<string>? Projects = null, bool ProjectUnlabeled = false,
    IReadOnlyList<string>? Topics = null, bool TopicUnlabeled = false,
    int Limit = Repository.ReviewListLimit);

/// <summary>One label value in use and how many threads carry it ("" = threads without the label).</summary>
public sealed class LabelCount
{
    public string Name { get; set; } = "";
    public int Threads { get; set; }
}

public sealed record ThreadLabels(IReadOnlyList<LabelCount> Clients, IReadOnlyList<LabelCount> Projects, IReadOnlyList<LabelCount> Topics);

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

    /// <summary>Several settings in one read; a key without a value is absent.</summary>
    public IReadOnlyDictionary<string, string> GetSettings(IReadOnlyCollection<string> keys)
    {
        using var c = Db.Open();
        return c.Query<(string Key, string? Value)>("SELECT key, value FROM settings WHERE key IN @keys", new { keys })
            .Where(x => x.Value is not null).ToDictionary(x => x.Key, x => x.Value!);
    }

    public void SetSetting(string key, string? value)
    {
        using var c = Db.Open();
        c.Execute("INSERT INTO settings(key,value) VALUES(@key,@value) ON CONFLICT(key) DO UPDATE SET value=excluded.value",
            new { key, value });
    }

    // ------------------------------------------------------------------ audit
    /// <summary>Who made a change: the running program (desktop app, CLI, MCP server) and the Windows account.</summary>
    private static Func<string> _actor = () => $"{System.Diagnostics.Process.GetCurrentProcess().ProcessName}/{Environment.UserName}";

    /// <summary>Who is writing (audit log, holds): a fixed value, or one that changes (the MCP client is known only once it connects).</summary>
    public static string Actor { get => _actor(); set => _actor = () => value; }

    public static void SetActor(Func<string> actor) => _actor = actor;

    public sealed class AuditEntry
    {
        public long Id { get; set; }
        public DateTime AtUtc { get; set; }
        public string Actor { get; set; } = "";
        public string Action { get; set; } = "";
        public string Entity { get; set; } = "";
        public string EntityId { get; set; } = "";
        public string Detail { get; set; } = "";
    }

    internal static void Audit(IDbConnection c, IDbTransaction? tx, string action, string entity = "", string entityId = "", string detail = "") =>
        c.Execute("INSERT INTO audit_log(at_utc,actor,action,entity,entity_id,detail) VALUES(@now,@Actor,@action,@entity,@entityId,@detail)",
            new { now = DateTime.UtcNow, Actor, action, entity, entityId, detail }, tx);

    /// <summary>Records one change made outside the repository's own write methods (settings, setup decisions).</summary>
    public void RecordAudit(string action, string entity = "", string entityId = "", string detail = "")
    {
        using var c = Db.Open();
        Audit(c, null, action, entity, entityId, detail);
    }

    public IReadOnlyList<AuditEntry> GetAuditLog(int limit = 1000)
    {
        using var c = Db.Open();
        return c.Query<AuditEntry>("SELECT * FROM audit_log ORDER BY id DESC LIMIT @limit", new { limit }).ToList();
    }

    // ------------------------------------------------------------------ rules
    public RuleSet LoadRules()
    {
        using var c = Db.Open();
        return new RuleSet
        {
            InternalDomains = c.Query<InternalDomainRule>("SELECT * FROM internal_domains ORDER BY id").ToList(),
            ClientDomains = c.Query<ClientDomainRule>("SELECT * FROM client_domains ORDER BY id").ToList(),
            Projects = LoadProjects(c),
            InternalTopics = c.Query<InternalTopicRule>("SELECT * FROM internal_topics ORDER BY id").ToList(),
            Neutral = c.Query<NeutralParticipantRule>("SELECT * FROM neutral_participants ORDER BY id").ToList(),
        };
    }

    private static List<ProjectRule> LoadProjects(IDbConnection c)
    {
        var projects = c.Query<ProjectRule>("SELECT * FROM project_rules ORDER BY id").ToList();
        var parties = c.Query<ProjectParty>("SELECT * FROM project_parties ORDER BY id").ToLookup(p => p.ProjectId);
        foreach (var p in projects) p.Parties = parties[p.Id].ToList();
        return projects;
    }

    public static string KindText(ProjectKind k) => k switch
    {
        ProjectKind.Recurring => "recurring",
        ProjectKind.OneOff => "oneoff",
        _ => "internal",
    };

    public static ProjectKind? ParseKind(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        "recurring" => ProjectKind.Recurring,
        "oneoff" or "one-off" or "one_off" => ProjectKind.OneOff,
        "internal" => ProjectKind.Internal,
        _ => null,
    };

    public void SaveRules(RuleSet rules)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        c.Execute("DELETE FROM internal_domains; DELETE FROM client_domains; DELETE FROM project_rules; DELETE FROM internal_topics; DELETE FROM neutral_participants;", transaction: tx);
        // Duplicates (same domain/pattern, any case) keep the first entry.
        c.Execute("INSERT OR IGNORE INTO neutral_participants(pattern,note) VALUES(@Pattern,@Note)",
            rules.Neutral.Where(r => !string.IsNullOrWhiteSpace(r.Pattern)), tx);
        c.Execute("INSERT OR IGNORE INTO internal_domains(domain) VALUES(@Domain)",
            rules.InternalDomains.Where(r => !string.IsNullOrWhiteSpace(r.Domain)), tx);
        c.Execute("INSERT OR IGNORE INTO client_domains(domain,client_name) VALUES(@Domain,@ClientName)",
            rules.ClientDomains.Where(r => !string.IsNullOrWhiteSpace(r.Domain)), tx);
        foreach (var pr in rules.Projects.Where(r => !string.IsNullOrWhiteSpace(r.ProjectName)))
        {
            var pid = c.ExecuteScalar<long?>("""
                INSERT OR IGNORE INTO project_rules(project_name,pattern,is_regex,client_name,kind,start_utc,end_utc,note)
                VALUES(@ProjectName,@Pattern,@IsRegex,@ClientName,@kind,@StartUtc,@EndUtc,@Note) RETURNING id
                """, new { pr.ProjectName, Pattern = pr.Pattern ?? "", pr.IsRegex, pr.ClientName, kind = KindText(pr.EffectiveKind),
                    pr.StartUtc, pr.EndUtc, pr.Note }, tx);
            if (pid is not { } id) continue;                         // duplicate of an earlier entry
            c.Execute("INSERT OR IGNORE INTO project_parties(project_id,pattern,role,name) VALUES(@id,@Pattern,@role,@Name)",
                pr.Parties.Where(x => !string.IsNullOrWhiteSpace(x.Pattern))
                    .Select(x => new { id, Pattern = x.Pattern.Trim().ToLowerInvariant(), role = PartyRoles.Normalize(x.Role), x.Name }), tx);
        }
        c.Execute("INSERT OR IGNORE INTO internal_topics(topic,keywords,folder_keywords) VALUES(@Topic,@Keywords,@FolderKeywords)",
            rules.InternalTopics.Where(r => !string.IsNullOrWhiteSpace(r.Topic)), tx);
        Audit(c, tx, "rules.save", "rules", "",
            $"internal={rules.InternalDomains.Count} client={rules.ClientDomains.Count} project={rules.Projects.Count} topics={rules.InternalTopics.Count} neutral={rules.Neutral.Count}");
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

    // ------------------------------------------------------------------ ingestion batch
    /// <summary>An email to store. <see cref="StageEml"/> writes the .eml to a temporary file; null = the write failed.</summary>
    public sealed record IngestItem(EmailRecord Email, string SourceKey, string FolderPath, Func<Ingestion.StagedEml?>? StageEml);
    public sealed record SkippedItem(string SourceKey, string? MessageClass);
    public sealed record FailedItem(string SourceKey, string Error);
    public sealed record BatchResult(int New, int Duplicates);

    /// <summary>
    /// Records a batch of one folder atomically: new emails, duplicates (same content hash → only an occurrence),
    /// non-email items and read errors. Items read successfully resolve their earlier issues.
    /// </summary>
    public BatchResult IngestBatch(long sourceId, string folderPath, IReadOnlyList<IngestItem> items,
        IReadOnlyList<SkippedItem>? skipped = null, IReadOnlyList<FailedItem>? errors = null)
    {
        var staged = new Dictionary<IngestItem, Ingestion.StagedEml?>(ReferenceEqualityComparer.Instance);
        try
        {
            StageEmls(items, staged);
            return SqliteBusy.Retry(() => IngestBatchCore(sourceId, folderPath, items, skipped ?? [], errors ?? [], staged));
        }
        finally { foreach (var s in staged.Values) s?.Discard(); }   // copies that were not needed after all
    }

    /// <summary>
    /// Writes the .eml of every item that will probably need one (new email, or a stored email whose .eml is missing) BEFORE
    /// the write transaction: building the MIME, reading PST attachments and flushing files does not happen while the
    /// database write lock is held, so the desktop app and the AI assistant are not kept waiting. Each goes to a temporary
    /// file of its own: only the transaction knows whether an item is new, a duplicate or a variant (other items of the
    /// batch, or another source, may store the same email first), so only it gives the file its final name.
    /// </summary>
    private void StageEmls(IReadOnlyList<IngestItem> items, Dictionary<IngestItem, Ingestion.StagedEml?> staged)
    {
        using var c = Db.Open();
        foreach (var it in items)
        {
            if (it.StageEml is null) continue;
            var existing = FindDuplicate(c, null, it.Email);
            if (existing is null || (existing.Purged == 0 && existing.EmlPath is null)) staged[it] = it.StageEml();
        }
    }

    private sealed class ExistingEmail
    {
        public long Id { get; set; }
        public string? EmlPath { get; set; }
        public long Purged { get; set; }
        public string AttachmentNames { get; set; } = "";
    }

    /// <summary>
    /// The existing email with the same content hash. Same sender, second, subject and body but different attachments
    /// (e.g. sent twice with another file) is a different email: it is stored under a variant hash instead of being merged.
    /// </summary>
    private static ExistingEmail? FindDuplicate(IDbConnection c, IDbTransaction? tx, EmailRecord e)
    {
        const string sql = "SELECT id, eml_path, purged, attachment_names FROM emails WHERE content_hash=@h";
        var existing = c.QuerySingleOrDefault<ExistingEmail>(sql, new { h = e.ContentHash }, tx);
        if (existing is null || Text.ContentHasher.SameAttachments(existing.AttachmentNames, e.AttachmentNames)) return existing;
        var variant = Text.ContentHasher.WithAttachments(e.ContentHash, e.AttachmentNames);
        e.ContentHash = variant;
        e.EmlPath = Ingestion.EmailFactory.EmlRelativePath(variant);
        return c.QuerySingleOrDefault<ExistingEmail>(sql, new { h = variant }, tx);
    }

    private BatchResult IngestBatchCore(long sourceId, string folderPath, IReadOnlyList<IngestItem> items,
        IReadOnlyList<SkippedItem> skipped, IReadOnlyList<FailedItem> errors, Dictionary<IngestItem, Ingestion.StagedEml?> staged)
    {
        // staged ahead; only an item whose state changed since is written here
        Evidence.EmlFingerprint? Eml(IngestItem it, string path)
        {
            if (!staged.TryGetValue(it, out var s)) staged[it] = s = it.StageEml!();
            return s is not null && s.Place(path) ? s.Fingerprint : null;
        }
        using var c = Db.Open();
        using var tx = c.BeginTransaction(deferred: false);   // the write lock: no other scan decides about the same email now
        var now = DateTime.UtcNow;
        int added = 0, dups = 0;
        foreach (var it in items)
        {
            var e = it.Email;
            var existing = FindDuplicate(c, tx, e);
            long id;
            bool emlOk = true;
            if (existing is not null)
            {
                id = existing.Id; dups++;
                // Heal a missing .eml (an earlier write failed) from this copy. Purged emails stay purged.
                if (existing.Purged == 0 && existing.EmlPath is null && it.StageEml is not null && e.EmlPath is not null)
                {
                    var fp = Eml(it, e.EmlPath);
                    emlOk = fp is not null;
                    if (fp is not null)
                        c.Execute("UPDATE emails SET eml_path=@p, eml_sha256=@Sha256, eml_size=@Size, eml_hashed_utc=@now WHERE id=@id",
                            new { p = e.EmlPath, fp.Sha256, fp.Size, now, id }, tx);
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
                if (it.StageEml is not null && e.EmlPath is not null)
                {
                    var fp = Eml(it, e.EmlPath);
                    emlOk = fp is not null;
                    if (fp is null) c.Execute("UPDATE emails SET eml_path=NULL WHERE id=@id", new { id }, tx);
                    else c.Execute("UPDATE emails SET eml_sha256=@Sha256, eml_size=@Size, eml_hashed_utc=@now WHERE id=@id",
                        new { fp.Sha256, fp.Size, now, id }, tx);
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

    // ------------------------------------------------------------------ classification
    public IReadOnlyList<long> GetThreadIds()
    {
        using var c = Db.Open();
        return c.Query<long>("SELECT id FROM threads ORDER BY id").ToList();
    }

    /// <summary>
    /// The emails of a thread with only what classification reads (participants, subject, new text, folder, date) — not the
    /// full quoted body, which is most of the table: reclassifying a large archive reads a fraction of the data.
    /// </summary>
    public IReadOnlyList<EmailRecord> GetThreadEmailsForClassification(long threadId, IDbConnection c) =>
        c.Query<EmailRecord>("""
            SELECT id, sender_address, to_list, cc_list, bcc_list, subject, body_delta, folder_path, sent_utc
            FROM emails WHERE thread_id=@threadId AND purged=0 ORDER BY sent_utc, id
            """, new { threadId }).ToList();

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

    /// <summary>
    /// The emails of a thread with what a prompt shows. The full text (with every quoted message, most of the table) is read
    /// for the first email only, and only when its own text is short: the one case a prompt needs it
    /// (<see cref="Analysis.AnalysisPrompt.BodyFor"/>). BodyText is empty otherwise.
    /// </summary>
    public IReadOnlyList<EmailRecord> GetThreadEmailsForPrompt(long threadId, IDbConnection c)
    {
        var emails = c.Query<EmailRecord>("""
            SELECT id, thread_id, sent_utc, sender_name, sender_address, to_list, cc_list, subject, attachment_names, body_delta
            FROM emails WHERE thread_id=@threadId AND purged=0 ORDER BY sent_utc, id
            """, new { threadId }).ToList();
        if (emails.Count > 0 && (emails[0].BodyDelta ?? "").Length < Analysis.AnalysisPrompt.ShortBodyChars)
            emails[0].BodyText = c.ExecuteScalar<string?>("SELECT body_text FROM emails WHERE id=@Id", new { emails[0].Id }) ?? "";
        return emails;
    }

    /// <summary>
    /// The participants of a whole thread, but only the emails of one page (bodies cut to <paramref name="bodyChars"/> + 1
    /// characters, so the caller sees whether there is more), in thread order: reading page 1 of a thread of 900 emails
    /// must not read 900 bodies.
    /// </summary>
    public (IReadOnlyList<string> Participants, IReadOnlyList<EmailWithAssessment> Page) GetThreadPage(long threadId, int offset, int limit, int bodyChars)
    {
        using var perfScope = Diagnostics.Perf.Measure("Repository.GetThreadPage");
        using var c = Db.Open();
        var all = c.Query<EmailRecord>("""
            SELECT id, sender_address, to_list, cc_list, bcc_list FROM emails INDEXED BY ix_emails_people
            WHERE purged=0 AND thread_id=@threadId ORDER BY sent_utc, id
            """, new { threadId }).ToList();
        var participants = all.SelectMany(e => e.ParticipantAddresses()).Select(a => a.ToLowerInvariant())
            .Distinct().Order(StringComparer.Ordinal).ToList();
        var ids = all.Skip(offset).Take(limit).Select(e => e.Id).ToList();
        if (ids.Count == 0) return (participants, []);
        var emails = c.Query<EmailRecord>("""
            SELECT id, thread_id, sent_utc, sender_name, sender_address, to_list, cc_list, subject, attachment_names,
                   substr(body_delta, 1, @chars) AS body_delta
            FROM emails WHERE id IN @ids
            """, new { ids, chars = bodyChars + 1 }).ToDictionary(e => e.Id);
        var assess = c.Query<EmailAssessment>("SELECT * FROM assessments WHERE email_id IN @ids", new { ids }).ToDictionary(a => a.EmailId);
        return (participants, ids.Where(emails.ContainsKey).Select(id => new EmailWithAssessment(emails[id], assess.GetValueOrDefault(id))).ToList());
    }

    /// <summary>True when at least one email of the thread is decided KEEP (manual > rule > AI).</summary>
    public bool ThreadHasKeep(long threadId)
    {
        using var c = Db.Open();
        return c.ExecuteScalar<int>($"""
            SELECT EXISTS (SELECT 1 FROM assessments a WHERE a.thread_id = @threadId
                           AND {SqlText.FinalA} = 0)
            """, new { threadId }) == 1;
    }

    /// <summary>Live email ids of a thread in prompt order (sent, id), read from the people index only (v17).</summary>
    public IReadOnlyList<long> GetThreadEmailIds(long threadId, IDbConnection? conn = null)
    {
        var c = conn ?? Db.Open();
        try
        {
            return c.Query<long>("SELECT id FROM emails INDEXED BY ix_emails_people WHERE purged=0 AND thread_id=@threadId ORDER BY sent_utc, id",
                new { threadId }).ToList();
        }
        finally { if (conn is null) c.Dispose(); }
    }

    /// <summary>
    /// The scoring queue for a claim filter: threads a claim can hand out now, threads handed back and waiting
    /// (<c>release_threads</c>), and threads leased to someone else.
    /// </summary>
    public (int Claimable, int Deferred, int Leased) CountClaimQueue(Analysis.ClaimFilter filter)
    {
        using var c = Db.Open();
        var (where, p) = ClaimFilterSql(filter);
        p.Add("now", DateTime.UtcNow);
        using var r = c.ExecuteReader($"""
            SELECT COALESCE(SUM(CASE WHEN (analysis_status IN (0,5) OR (analysis_status=1 AND lease_until_utc < @now))
                                      AND (claim_deferred_until_utc IS NULL OR claim_deferred_until_utc <= @now) THEN 1 ELSE 0 END),0),
                   COALESCE(SUM(CASE WHEN (analysis_status IN (0,5) OR (analysis_status=1 AND lease_until_utc < @now))
                                      AND claim_deferred_until_utc > @now THEN 1 ELSE 0 END),0),
                   COALESCE(SUM(CASE WHEN analysis_status=1 AND lease_until_utc >= @now THEN 1 ELSE 0 END),0)
            FROM threads t WHERE "group" <> 0 {where}
            """, p);
        r.Read();
        return (r.GetInt32(0), r.GetInt32(1), r.GetInt32(2));
    }

    /// <summary>Extra WHERE terms (each starting with AND) for a claim filter on threads aliased <c>t</c>.</summary>
    private static (string Where, DynamicParameters P) ClaimFilterSql(Analysis.ClaimFilter f)
    {
        var p = new DynamicParameters();
        var sb = new System.Text.StringBuilder();
        if (f.Group is { } g) { sb.Append(" AND t.\"group\"=@g"); p.Add("g", (int)g); }
        if (!string.IsNullOrWhiteSpace(f.Client)) { sb.Append(" AND t.client_name LIKE @client ESCAPE '!'"); p.Add("client", SqlText.Contains(f.Client)); }
        if (!string.IsNullOrWhiteSpace(f.Project)) { sb.Append(" AND t.project_name LIKE @project ESCAPE '!'"); p.Add("project", SqlText.Contains(f.Project)); }
        if (f.ThreadIds is { Count: > 0 } ids) { sb.Append(" AND t.id IN @ids"); p.Add("ids", ids.ToArray()); }
        return (sb.ToString(), p);
    }

    public void UpdateClassifications(IEnumerable<(long ThreadId, Classification.ClassificationResult R)> results) =>
        UpdateClassificationsRetry(results.ToList());

    private void UpdateClassificationsRetry(IReadOnlyList<(long ThreadId, Classification.ClassificationResult R)> results) =>
        SqliteBusy.Retry(() => UpdateClassificationsCore(results));

    private void UpdateClassificationsCore(IEnumerable<(long ThreadId, Classification.ClassificationResult R)> results)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        c.Execute("""
            UPDATE threads SET "group"=@Group, client_name=@ClientName, project_name=@ProjectName, internal_topic=@InternalTopic,
              project_kind=@ProjectKind WHERE id=@ThreadId
            """,
            results.Select(x => new
            {
                x.ThreadId, Group = (int)x.R.Group, x.R.ClientName, x.R.ProjectName, x.R.InternalTopic,
                ProjectKind = x.R.ProjectKind is { } k ? KindText(k) : null,
            }), tx);
        tx.Commit();
    }

    // ------------------------------------------------------------------ manual classification
    /// <summary>A thread's manual classification: it wins over the rules on every reclassification until cleared.</summary>
    public sealed class ClassificationOverride
    {
        public long Id { get; set; }
        public ThreadGroup ClassOverrideGroup { get; set; }
        public string? ClassOverrideClient { get; set; }
        public string? ClassOverrideProject { get; set; }
        public string? ClassOverrideTopic { get; set; }
        public string? ClassOverrideNote { get; set; }
    }

    public Dictionary<long, ClassificationOverride> GetClassificationOverrides()
    {
        using var c = Db.Open();
        return c.Query<ClassificationOverride>("""
            SELECT id, class_override_group, class_override_client, class_override_project, class_override_topic, class_override_note
            FROM threads WHERE class_override_group IS NOT NULL
            """).ToDictionary(o => o.Id);
    }

    /// <summary>
    /// Classifies threads by hand and applies it at once. CLIENT needs a client (project optional → sub-folder); PROJECT needs a
    /// project (client optional — the kind is taken from the project rule of that name, one-off when a client is given);
    /// INTERNAL takes an optional topic.
    /// </summary>
    public int SetThreadClassification(IReadOnlyCollection<long> threadIds, ThreadGroup group, string? client, string? project,
        string? topic, string? note)
    {
        var n = SetThreadClassificationCore(threadIds, group, client, project, topic, note);
        Analysis.RetentionRules.Apply(this, [.. threadIds]);   // group/client/project rules follow the new group
        return n;
    }

    private int SetThreadClassificationCore(IReadOnlyCollection<long> threadIds, ThreadGroup group, string? client, string? project,
        string? topic, string? note)
    {
        client = string.IsNullOrWhiteSpace(client) ? null : client.Trim();
        project = string.IsNullOrWhiteSpace(project) ? null : project.Trim();
        topic = string.IsNullOrWhiteSpace(topic) ? null : topic.Trim();
        switch (group)
        {
            case ThreadGroup.Client when client is null: throw new ArgumentException("CLIENT needs a client name.");
            case ThreadGroup.Project when project is null: throw new ArgumentException("PROJECT needs a project name.");
            case ThreadGroup.Unclassified: throw new ArgumentException("Use clear to remove a manual classification.");
        }
        var rules = LoadRules();
        var result = ResolveOverride(rules, new ClassificationOverride
        {
            ClassOverrideGroup = group, ClassOverrideClient = client, ClassOverrideProject = project, ClassOverrideTopic = topic,
        });
        return SqliteBusy.Retry(() =>
        {
            using var c = Db.Open();
            using var tx = c.BeginTransaction();
            var n = c.Execute("""
                UPDATE threads SET class_override_group=@g, class_override_client=@client, class_override_project=@project,
                  class_override_topic=@topic, class_override_note=@note, class_override_utc=@now,
                  "group"=@g, client_name=@rc, project_name=@rp, internal_topic=@rt, project_kind=@kind
                WHERE id=@id
                """, threadIds.Select(id => new
                {
                    id, g = (int)group, client, project, topic, note, now = DateTime.UtcNow,
                    rc = result.ClientName, rp = result.ProjectName, rt = result.InternalTopic,
                    kind = result.ProjectKind is { } k ? KindText(k) : null,
                }), tx);
            Audit(c, tx, "classify.manual", "threads", string.Join(",", threadIds.Take(50)),
                $"{group.ToString().ToUpperInvariant()} client={client} project={project} topic={topic} note={note}");
            tx.Commit();
            return n;
        });
    }

    /// <summary>Removes manual classifications; the next reclassification applies the rules again.</summary>
    public int ClearThreadClassification(IReadOnlyCollection<long> threadIds) => SqliteBusy.Retry(() =>
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        var n = c.Execute("""
            UPDATE threads SET class_override_group=NULL, class_override_client=NULL, class_override_project=NULL,
              class_override_topic=NULL, class_override_note=NULL, class_override_utc=NULL
            WHERE id=@id AND class_override_group IS NOT NULL
            """, threadIds.Select(id => new { id }), tx);
        Audit(c, tx, "classify.manual_clear", "threads", string.Join(",", threadIds.Take(50)), $"{n} thread(s)");
        tx.Commit();
        return n;
    });

    /// <summary>The classification a manual override stands for (project kind taken from the matching project rule).</summary>
    public static Classification.ClassificationResult ResolveOverride(RuleSet rules, ClassificationOverride o)
    {
        switch (o.ClassOverrideGroup)
        {
            case ThreadGroup.Client:
                return new(ThreadGroup.Client, o.ClassOverrideClient, o.ClassOverrideProject, null,
                    o.ClassOverrideProject is null ? null : ProjectKind.Recurring);
            case ThreadGroup.Project:
            {
                var rule = rules.Projects.FirstOrDefault(p => string.Equals(p.ProjectName.Trim(), o.ClassOverrideProject, StringComparison.OrdinalIgnoreCase));
                var kind = rule?.EffectiveKind ?? (o.ClassOverrideClient is null ? ProjectKind.Internal : ProjectKind.OneOff);
                var client = o.ClassOverrideClient ?? (kind == ProjectKind.OneOff ? rule?.ClientName : null);
                return new(ThreadGroup.Project, client, o.ClassOverrideProject, null, kind);
            }
            default:
                return new(ThreadGroup.Internal, null, null, o.ClassOverrideTopic ?? Classification.ThreadClassifier.DefaultInternalTopic);
        }
    }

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

    public PipelineStats GetStats()
    {
        using var perfScope = Diagnostics.Perf.Measure("Repository.GetStats");
        using var c = Db.Open();
        return c.QuerySingle<PipelineStats>($"""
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
              (SELECT COUNT(*) FROM threads WHERE analysis_status IN (0,1,5)) AS threads_pending,
              (SELECT COUNT(*) FROM threads WHERE analysis_status=5) AS threads_needing_update,
              (SELECT COUNT(*) FROM assessments WHERE {SqlText.Final}=0) AS keep,
              (SELECT COUNT(*) FROM assessments WHERE {SqlText.Final}=1) AS "delete",
              (SELECT COUNT(*) FROM threads WHERE "group"=1) AS client,
              (SELECT COUNT(*) FROM threads WHERE "group"=2) AS project,
              (SELECT COUNT(*) FROM threads WHERE "group"=3) AS internal
            """);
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
