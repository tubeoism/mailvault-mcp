using Dapper;
using MailVault.Core.Data;

namespace MailVault.Core.Evidence;

public sealed record HoldInfo(long Id, string Name, string? Matter, string? Reason, string CreatedBy, DateTime CreatedUtc,
    DateTime? ReleasedUtc, string? ReleasedBy, string? ReleaseReason, int Emails, int Threads)
{
    public bool IsOpen => ReleasedUtc is null;
}

public sealed record HeldEmail(string Citation, long EmailId, long? ThreadId, DateTime? Sent, string From, string Subject,
    bool WholeThread, string? Sha256, bool Purged, bool HasEml);

public sealed record HoldChange(long HoldId, int EmailsAdded, int ThreadsAdded, int AlreadyHeld, IReadOnlyList<long> NotFound);

/// <summary>
/// Legal holds: a named matter (dispute, audit, inquiry) whose emails must be preserved. An email held directly or through
/// its whole thread (which also covers emails that join the thread later) is never purged while the hold is open.
/// Every change is audited; a hold is released, never deleted, so its history stays.
/// </summary>
public sealed class HoldService(Repository repo)
{
    public HoldInfo Create(string name, string? matter, string? reason)
    {
        name = (name ?? "").Trim();
        if (name.Length is 0 or > 120) throw new ArgumentException("Give the hold a name (1-120 characters), e.g. 'Tranh chấp phí — Delta 2024'.");
        using var c = repo.Db.Open();
        if (c.ExecuteScalar<int>("SELECT COUNT(*) FROM holds WHERE LOWER(TRIM(name))=LOWER(@name)", new { name }) > 0)
            throw new ArgumentException($"A hold named '{name}' already exists.");
        var id = c.ExecuteScalar<long>("""
            INSERT INTO holds(name, matter, reason, created_by, created_utc) VALUES(@name, @matter, @reason, @by, @now) RETURNING id
            """, new { name, matter = Blank(matter), reason = Blank(reason), by = Repository.Actor, now = DateTime.UtcNow });
        repo.RecordAudit("hold.create", "hold", id.ToString(System.Globalization.CultureInfo.InvariantCulture), name);
        return Get(id)!;
    }

    public IReadOnlyList<HoldInfo> List(bool includeReleased = true)
    {
        using var c = repo.Db.Open();
        return c.Query<HoldRow>(Select + (includeReleased ? "" : " WHERE h.released_utc IS NULL") + " ORDER BY h.released_utc IS NOT NULL, h.created_utc DESC")
            .Select(r => r.ToInfo()).ToList();
    }

    public HoldInfo? Get(long id)
    {
        using var c = repo.Db.Open();
        return c.QuerySingleOrDefault<HoldRow>(Select + " WHERE h.id=@id", new { id })?.ToInfo();
    }

    public HoldInfo Require(long id) => Get(id) ?? throw new ArgumentException($"Hold {id} not found.");

    /// <summary>Adds emails and/or whole threads (their current emails, and any that join them later).</summary>
    public HoldChange Add(long holdId, IReadOnlyCollection<long>? emailIds, IReadOnlyCollection<long>? threadIds, string? note)
    {
        var hold = Require(holdId);
        if (!hold.IsOpen) throw new InvalidOperationException($"Hold '{hold.Name}' was released; create a new one.");
        if ((emailIds?.Count ?? 0) + (threadIds?.Count ?? 0) == 0) throw new ArgumentException("Give email_ids and/or thread_ids.");
        using var c = repo.Db.Open();
        using var tx = c.BeginTransaction();
        var now = DateTime.UtcNow;
        int emails = 0, threads = 0, already = 0;
        var notFound = new List<long>();
        foreach (var t in threadIds ?? [])
        {
            if (c.ExecuteScalar<int>("SELECT COUNT(*) FROM threads WHERE id=@t", new { t }, tx) == 0) { notFound.Add(t); continue; }
            var n = c.Execute("""
                INSERT OR IGNORE INTO hold_items(hold_id, kind, thread_id, added_by, added_utc, note) VALUES(@holdId, 'thread', @t, @by, @now, @note)
                """, new { holdId, t, by = Repository.Actor, now, note = Blank(note) }, tx);
            if (n == 0) already++; else threads++;
            // The current emails are held one by one too, so they stay held even if threads are rebuilt or merged later.
            emails += c.Execute("""
                INSERT OR IGNORE INTO hold_items(hold_id, kind, email_id, thread_id, added_by, added_utc, note)
                SELECT @holdId, 'email', id, thread_id, @by, @now, @note FROM emails WHERE thread_id=@t
                """, new { holdId, t, by = Repository.Actor, now, note = Blank(note) }, tx);
        }
        foreach (var e in emailIds ?? [])
        {
            var tid = c.QuerySingleOrDefault<long?>("SELECT thread_id FROM emails WHERE id=@e", new { e }, tx);
            if (c.ExecuteScalar<int>("SELECT COUNT(*) FROM emails WHERE id=@e", new { e }, tx) == 0) { notFound.Add(e); continue; }
            var n = c.Execute("""
                INSERT OR IGNORE INTO hold_items(hold_id, kind, email_id, thread_id, added_by, added_utc, note) VALUES(@holdId, 'email', @e, @tid, @by, @now, @note)
                """, new { holdId, e, tid, by = Repository.Actor, now, note = Blank(note) }, tx);
            if (n == 0) already++; else emails++;
        }
        Repository.Audit(c, tx, "hold.add", "hold", holdId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            $"emails {string.Join(',', emailIds ?? [])} threads {string.Join(',', threadIds ?? [])}" + (note is null ? "" : $" — {note}"));
        tx.Commit();
        return new HoldChange(holdId, emails, threads, already, notFound);
    }

    /// <summary>Takes items out of an open hold (an email added by mistake). Whole-thread entries are removed with their emails.</summary>
    public int Remove(long holdId, IReadOnlyCollection<long>? emailIds, IReadOnlyCollection<long>? threadIds, string reason)
    {
        var hold = Require(holdId);
        if (!hold.IsOpen) throw new InvalidOperationException($"Hold '{hold.Name}' was released.");
        if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("Give a reason for taking items out of a hold (audited).");
        using var c = repo.Db.Open();
        using var tx = c.BeginTransaction();
        var n = 0;
        foreach (var t in threadIds ?? [])
            n += c.Execute("DELETE FROM hold_items WHERE hold_id=@holdId AND thread_id=@t", new { holdId, t }, tx);
        foreach (var e in emailIds ?? [])
            n += c.Execute("DELETE FROM hold_items WHERE hold_id=@holdId AND kind='email' AND email_id=@e", new { holdId, e }, tx);
        Repository.Audit(c, tx, "hold.remove", "hold", holdId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            $"emails {string.Join(',', emailIds ?? [])} threads {string.Join(',', threadIds ?? [])} — {reason}");
        tx.Commit();
        return n;
    }

    public HoldInfo Release(long holdId, string reason)
    {
        var hold = Require(holdId);
        if (!hold.IsOpen) throw new InvalidOperationException($"Hold '{hold.Name}' is already released.");
        if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("Give a reason for releasing the hold (audited).");
        using (var c = repo.Db.Open())
            c.Execute("UPDATE holds SET released_utc=@now, released_by=@by, release_reason=@reason WHERE id=@holdId",
                new { now = DateTime.UtcNow, by = Repository.Actor, reason = reason.Trim(), holdId });
        repo.RecordAudit("hold.release", "hold", holdId.ToString(System.Globalization.CultureInfo.InvariantCulture), reason.Trim());
        return Require(holdId);
    }

    /// <summary>Every email the hold covers (directly or through a held thread), oldest first.</summary>
    public IReadOnlyList<HeldEmail> Emails(long holdId, int limit = int.MaxValue, int offset = 0)
    {
        using var c = repo.Db.Open();
        return c.Query<HeldRow>("""
            SELECT e.id, e.thread_id, e.sent_utc AS sent, e.sender_name, e.sender_address, e.subject, e.eml_sha256 AS sha256, e.purged,
                   (e.eml_path IS NOT NULL) AS has_eml,
                   EXISTS (SELECT 1 FROM hold_items x WHERE x.hold_id=@holdId AND x.kind='thread' AND x.thread_id=e.thread_id) AS whole_thread
            FROM emails e
            WHERE e.id IN (SELECT email_id FROM hold_items WHERE hold_id=@holdId AND email_id IS NOT NULL)
               OR e.thread_id IN (SELECT thread_id FROM hold_items WHERE hold_id=@holdId AND kind='thread')
            ORDER BY e.sent_utc, e.id LIMIT @limit OFFSET @offset
            """, new { holdId, limit = (long)Math.Min(limit, int.MaxValue), offset }).Select(r => r.ToHeld()).ToList();
    }

    private const string Select = """
        SELECT h.id, h.name, h.matter, h.reason, h.created_by, h.created_utc, h.released_utc, h.released_by, h.release_reason,
               (SELECT COUNT(*) FROM emails e WHERE e.id IN (SELECT email_id FROM hold_items WHERE hold_id=h.id AND email_id IS NOT NULL)
                                                 OR e.thread_id IN (SELECT thread_id FROM hold_items WHERE hold_id=h.id AND kind='thread')) AS emails,
               (SELECT COUNT(*) FROM hold_items WHERE hold_id=h.id AND kind='thread') AS threads
        FROM holds h
        """;

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private sealed class HoldRow
    {
        public long Id { get; set; }
        public string Name { get; set; } = "";
        public string? Matter { get; set; }
        public string? Reason { get; set; }
        public string CreatedBy { get; set; } = "";
        public DateTime CreatedUtc { get; set; }
        public DateTime? ReleasedUtc { get; set; }
        public string? ReleasedBy { get; set; }
        public string? ReleaseReason { get; set; }
        public int Emails { get; set; }
        public int Threads { get; set; }
        public HoldInfo ToInfo() => new(Id, Name, Matter, Reason, CreatedBy, CreatedUtc, ReleasedUtc, ReleasedBy, ReleaseReason, Emails, Threads);
    }

    private sealed class HeldRow
    {
        public long Id { get; set; }
        public long? ThreadId { get; set; }
        public DateTime? Sent { get; set; }
        public string? SenderName { get; set; }
        public string? SenderAddress { get; set; }
        public string Subject { get; set; } = "";
        public string? Sha256 { get; set; }
        public bool Purged { get; set; }
        public bool HasEml { get; set; }
        public bool WholeThread { get; set; }
        public HeldEmail ToHeld() => new(ThreadId is { } t ? $"E{Id}/T{t}" : $"E{Id}", Id, ThreadId, Sent,
            string.IsNullOrWhiteSpace(SenderName) ? SenderAddress ?? "?" : $"{SenderName} <{SenderAddress}>", Subject, WholeThread, Sha256, Purged, HasEml);
    }
}
