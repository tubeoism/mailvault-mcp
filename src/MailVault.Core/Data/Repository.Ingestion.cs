using System.Data;
using Dapper;
using Microsoft.Data.Sqlite;
using MailVault.Core.Domain;

namespace MailVault.Core.Data;

public sealed partial class Repository
{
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
}
