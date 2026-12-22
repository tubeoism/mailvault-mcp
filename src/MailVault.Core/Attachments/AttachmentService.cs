using System.Globalization;
using System.Security.Cryptography;
using Dapper;
using MailVault.Core.Data;
using MimeKit;

namespace MailVault.Core.Attachments;

public sealed record AttachmentProgress(int EmailsWithAttachments, int Scanned, int Pending, int Texts, int Ok, int Empty, int Unsupported, int Failed, int TooLarge);

public sealed record AttachmentRunResult(int Emails, int Attachments, int NewTexts, int ReusedTexts, int Errors, int Remaining);

public sealed record AttachmentInfo(long EmailId, int Ordinal, string FileName, string? ContentType, long Size, string Status, int Chars, string? Error);

public sealed record AttachmentText(long EmailId, int Ordinal, string FileName, string Status, string Text, bool Truncated, string Citation);

/// <summary>
/// Reads the attachments inside the stored .eml files (read-only) and keeps their text, deduplicated by the SHA-256 of
/// the attachment bytes. Resumable and incremental: an email is scanned once per extractor version; new mail is picked up
/// by the next run. Large or unsupported files are recorded with their status, never silently skipped.
/// </summary>
public sealed class AttachmentService(Repository repo, Workspace workspace)
{
    private const string Candidates = "e.purged = 0 AND e.eml_path IS NOT NULL AND e.attachment_count > 0";

    public AttachmentProgress Progress()
    {
        using var perfScope = Diagnostics.Perf.Measure("AttachmentService.Progress");
        using var c = repo.Db.Open();
        var v = new { version = AttachmentTextExtractor.Version };
        var total = c.ExecuteScalar<int>($"SELECT COUNT(*) FROM emails e WHERE {Candidates}");
        var scanned = c.ExecuteScalar<int>($"SELECT COUNT(*) FROM emails e JOIN attachment_scans s ON s.email_id = e.id AND s.version = @version WHERE {Candidates}", v);
        var st = c.Query<(string Status, int N)>("SELECT status, COUNT(*) FROM attachment_texts GROUP BY status").ToDictionary(x => x.Status, x => x.N);
        return new AttachmentProgress(total, scanned, total - scanned, st.Values.Sum(), st.GetValueOrDefault("ok"), st.GetValueOrDefault("empty"),
            st.GetValueOrDefault("unsupported"), st.GetValueOrDefault("failed"), st.GetValueOrDefault("too_large"));
    }

    /// <summary>Scans up to <paramref name="maxEmails"/> pending emails (all when null); emails kept by the review first, newest first.</summary>
    public AttachmentRunResult Run(int? maxEmails = null, IProgress<Ingestion.PipelineProgress>? progress = null, CancellationToken ct = default)
    {
        var maxBytes = long.Parse(Setup.WorkspaceSettings.Get(repo, Setup.WorkspaceSettings.AttachmentMaxMb), CultureInfo.InvariantCulture) * 1024 * 1024;
        List<(long Id, string Path)> pending;
        using (var c = repo.Db.Open())
            pending = c.Query<(long, string)>($"""
                SELECT e.id, e.eml_path FROM emails e
                LEFT JOIN attachment_scans s ON s.email_id = e.id AND s.version = @version
                LEFT JOIN assessments a ON a.email_id = e.id
                WHERE {Candidates} AND s.email_id IS NULL
                ORDER BY CASE {SqlText.FinalA} WHEN 0 THEN 0 WHEN 1 THEN 2 ELSE 1 END, e.sent_utc DESC
                LIMIT @limit
                """, new { version = AttachmentTextExtractor.Version, limit = (long)(maxEmails ?? int.MaxValue) }).ToList();
        int emails = 0, attachments = 0, fresh = 0, reused = 0, errors = 0;
        for (int i = 0; i < pending.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (i % 25 == 0) progress?.Report(new Ingestion.PipelineProgress("attachments", "Reading attachment text", i, pending.Count));
            var (emailId, rel) = pending[i];
            List<StoredAttachment> parts;
            string? error = null;
            try { parts = ReadAttachments(workspace.Resolve(rel), maxBytes); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ParseException)
            {
                parts = [];
                error = ex.Message;
                errors++;
            }
            // Text extraction (PDF/Office parsing) runs before the write transaction, so the database write lock is held
            // only for the inserts and other sessions (the desktop app, the AI assistant) are not kept waiting.
            const string FindText = "SELECT id FROM attachment_texts WHERE sha256 = @sha AND extractor = @v";
            var prepared = new List<(int Ordinal, string Name, string? Type, long Size, string Sha, ExtractedText? Text, ReadOnlyMemory<byte>? Data)>();
            using (var rc = repo.Db.Open())
                foreach (var a in parts)
                {
                    var known = rc.QuerySingleOrDefault<long?>(FindText, new { sha = a.Sha, v = AttachmentTextExtractor.Version });
                    prepared.Add((a.Ordinal, a.Name, a.Type, a.Size, a.Sha, known is null ? Extract(a.Name, a.Size, a.Data, maxBytes) : null, a.Data));
                }
            using var c = repo.Db.Open();
            using var tx = c.BeginTransaction();
            c.Execute("DELETE FROM attachments WHERE email_id = @emailId", new { emailId }, tx);
            foreach (var (ordinal, name, type, size, sha, extracted, data) in prepared)
            {
                var textId = c.QuerySingleOrDefault<long?>(FindText, new { sha, v = AttachmentTextExtractor.Version }, tx);
                if (textId is null)
                {
                    var x = extracted ?? Extract(name, size, data, maxBytes);   // removed meanwhile (purge): extract now
                    textId = c.ExecuteScalar<long>("""
                        INSERT INTO attachment_texts(sha256, status, error, text, chars, extractor, extracted_utc)
                        VALUES(@sha, @Status, @Error, @Text, @chars, @v, @now)
                        ON CONFLICT(sha256) DO UPDATE SET status=excluded.status, error=excluded.error, text=excluded.text,
                          chars=excluded.chars, extractor=excluded.extractor, extracted_utc=excluded.extracted_utc
                        RETURNING id
                        """, new { sha, x.Status, x.Error, x.Text, chars = x.Text.Length, v = AttachmentTextExtractor.Version, now = DateTime.UtcNow }, tx);
                    fresh++;
                }
                else reused++;
                c.Execute("""
                    INSERT INTO attachments(email_id, ordinal, file_name, content_type, size, text_id) VALUES(@emailId, @ordinal, @name, @type, @size, @textId)
                    """, new { emailId, ordinal, name, type, size, textId }, tx);
                attachments++;
            }
            c.Execute("""
                INSERT INTO attachment_scans(email_id, version, scanned_utc, attachments, error) VALUES(@emailId, @v, @now, @n, @error)
                ON CONFLICT(email_id) DO UPDATE SET version=excluded.version, scanned_utc=excluded.scanned_utc, attachments=excluded.attachments, error=excluded.error
                """, new { emailId, v = AttachmentTextExtractor.Version, now = DateTime.UtcNow, n = parts.Count, error }, tx);
            tx.Commit();
            emails++;
        }
        // Each committed batch adds small FTS segments (29 on a real archive); merge them once at the end of a run.
        if (fresh > 0 && !ct.IsCancellationRequested)
            using (var c = repo.Db.Open())
                c.Execute("INSERT INTO attachment_fts(attachment_fts) VALUES('optimize')", commandTimeout: 0);
        progress?.Report(new Ingestion.PipelineProgress("attachments", "Attachment text done", pending.Count, pending.Count));
        if (emails > 0)
            repo.RecordAudit("attachments.extract", "store", "", $"{emails} email(s), {attachments} attachment(s), {fresh} new text(s), {errors} error(s)");
        return new AttachmentRunResult(emails, attachments, fresh, reused, errors, Progress().Pending);
    }

    /// <summary>Data is null when the attachment is over the limit (too_large, whatever its type) or of a type no extractor reads.</summary>
    internal static ExtractedText Extract(string name, long size, ReadOnlyMemory<byte>? data, long maxBytes) =>
        size > maxBytes ? new ExtractedText("too_large", "")
        : data is { } bytes && AttachmentTextExtractor.IsSupported(name) ? AttachmentTextExtractor.Extract(name, bytes)
        : new ExtractedText("unsupported", "");

    /// <summary>An attachment of a stored .eml: its decoded size and SHA-256, and its bytes only when within the limit and of a type whose text is read.</summary>
    internal sealed record StoredAttachment(int Ordinal, string Name, string? Type, long Size, string Sha, ReadOnlyMemory<byte>? Data);

    /// <summary>
    /// The attachments of a stored .eml in order: files (not inline images of the body) and attached emails. The message is
    /// parsed with persistent (file-backed) content and every part is decoded through a hashing stream that keeps the bytes
    /// only up to <paramref name="maxBytes"/> (none for a type without an extractor: pictures, archives), so a 1 GB attachment costs a hash, not gigabytes of memory.
    /// </summary>
    internal static List<StoredAttachment> ReadAttachments(string emlPath, long maxBytes)
    {
        var list = new List<StoredAttachment>();
        using var fs = new FileStream(emlPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var message = MimeMessage.Load(fs, persistent: true);
        var ordinal = 0;
        foreach (var part in message.BodyParts)
        {
            switch (part)
            {
                case MessagePart mp when mp.Message is not null:
                {
                    using var capture = new BoundedCapture(maxBytes);
                    mp.Message.WriteTo(capture);
                    var name = mp.ContentDisposition?.FileName ?? ((mp.Message.Subject ?? "message").Trim() + ".eml");
                    if (!name.EndsWith(".eml", StringComparison.OrdinalIgnoreCase)) name += ".eml";
                    list.Add(new StoredAttachment(ordinal++, name, "message/rfc822", capture.Length, capture.Sha256(), capture.Bytes()));
                    break;
                }
                case MimePart p when p.FileName is { Length: > 0 } && (p.IsAttachment || !p.ContentType.MediaType.Equals("image", StringComparison.OrdinalIgnoreCase)):
                {
                    using var capture = new BoundedCapture(maxBytes, keep: AttachmentTextExtractor.IsSupported(p.FileName));
                    p.Content?.DecodeTo(capture);
                    list.Add(new StoredAttachment(ordinal++, p.FileName, p.ContentType.MimeType, capture.Length, capture.Sha256(), capture.Bytes()));
                    break;
                }
            }
        }
        return list;
    }

    public IReadOnlyList<AttachmentInfo> ForEmail(long emailId)
    {
        using var c = repo.Db.Open();
        return c.Query<Row>("""
            SELECT a.email_id, a.ordinal, a.file_name, a.content_type, a.size, COALESCE(t.status, 'pending') AS status, COALESCE(t.chars, 0) AS chars, t.error
            FROM attachments a LEFT JOIN attachment_texts t ON t.id = a.text_id WHERE a.email_id = @emailId ORDER BY a.ordinal
            """, new { emailId }).Select(r => new AttachmentInfo(r.EmailId, (int)r.Ordinal, r.FileName, r.ContentType, r.Size, r.Status, (int)r.Chars, r.Error)).ToList();
    }

    public AttachmentText GetText(long emailId, int ordinal, int maxChars = 50_000)
    {
        using var c = repo.Db.Open();
        var r = c.QuerySingleOrDefault<(string FileName, string? Status, string? Text, long? ThreadId)>("""
            SELECT a.file_name, t.status, t.text, e.thread_id FROM attachments a JOIN emails e ON e.id = a.email_id
            LEFT JOIN attachment_texts t ON t.id = a.text_id WHERE a.email_id = @emailId AND a.ordinal = @ordinal
            """, new { emailId, ordinal });
        if (r.FileName is null) throw new ArgumentException($"Email {emailId} has no attachment #{ordinal} (or its attachments were not read yet: start_extract_attachments).");
        var text = r.Text ?? "";
        maxChars = Math.Clamp(maxChars, 200, AttachmentTextExtractor.MaxChars);
        var cut = text.Length > maxChars;
        return new AttachmentText(emailId, ordinal, r.FileName, r.Status ?? "pending", cut ? text[..maxChars] : text, cut,
            r.ThreadId is { } t ? $"E{emailId}/T{t}#A{ordinal}" : $"E{emailId}#A{ordinal}");
    }

    private sealed class Row
    {
        public long EmailId { get; set; }
        public long Ordinal { get; set; }
        public string FileName { get; set; } = "";
        public string? ContentType { get; set; }
        public long Size { get; set; }
        public string Status { get; set; } = "";
        public long Chars { get; set; }
        public string? Error { get; set; }
    }
}
