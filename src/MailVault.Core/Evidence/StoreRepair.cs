using Dapper;
using MailVault.Core.Data;

namespace MailVault.Core.Evidence;

/// <summary>What is wrong with the stored .eml of an email.</summary>
public enum StoreProblem
{
    /// <summary>The database names a file that does not exist (or no file at all, without an open issue about it).</summary>
    Missing,
    /// <summary>The file is not the one that was stored: its SHA-256 differs from the recorded one.</summary>
    Changed,
    /// <summary>The file may hold the content of a damaged email that differs from this one only by its attachments.</summary>
    Suspect,
}

/// <param name="Held">Under an open legal hold: reported only, never touched.</param>
/// <param name="Source">The source file it can be read from again; null when none is reachable.</param>
public sealed record StoreFinding(long EmailId, StoreProblem Problem, bool Held, string? Source)
{
    public bool Repairable => !Held && Source is not null;
}

/// <param name="Requeued">Emails whose .eml the next scan writes again from the source.</param>
public sealed record StoreRepairReport(int Checked, IReadOnlyList<StoreFinding> Findings, int Requeued);

/// <summary>
/// Finds stored emails whose .eml is missing or is not the file that was recorded, and has the next scan read them again
/// from their source. Older versions could overwrite the .eml of one email with a near-identical one stored at the same
/// moment. Nothing in the store is deleted here, and without <c>apply</c> nothing is written at all.
/// </summary>
public sealed class StoreRepairService(Repository repo, Workspace workspace)
{
    private sealed class Row
    {
        public long Id { get; set; }
        public string? EmlPath { get; set; }
        public string? EmlSha256 { get; set; }
    }

    private sealed class Twin
    {
        public long Id { get; set; }
        public DateTime? SentUtc { get; set; }
        public string? NormalizedSubject { get; set; }
        public string ContentHash { get; set; } = "";
        public string AttachmentNames { get; set; } = "";
    }

    private sealed class Occurrence
    {
        public long SourceId { get; set; }
        public string SourceKey { get; set; } = "";
        public string FolderPath { get; set; } = "";
        public string Path { get; set; } = "";
    }

    /// <summary>The caller holds the <see cref="WorkspaceLock"/> (no scan may run meanwhile).</summary>
    public StoreRepairReport Run(bool apply, IProgress<Ingestion.PipelineProgress>? progress = null, CancellationToken ct = default)
    {
        using var c = repo.Db.Open();
        var rows = c.Query<Row>("""
            SELECT id, eml_path, eml_sha256 FROM emails e WHERE purged=0
              AND (eml_path IS NOT NULL OR NOT EXISTS (
                SELECT 1 FROM email_occurrences o JOIN ingest_issues i ON i.source_id=o.source_id AND i.folder_path=o.folder_path
                  AND i.source_key=o.source_key AND i.kind='eml' AND i.resolved_utc IS NULL WHERE o.email_id=e.id))
            """).ToList();
        var problems = new Dictionary<long, StoreProblem>();
        for (var i = 0; i < rows.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (i % 500 == 0) progress?.Report(new Ingestion.PipelineProgress("repair-store", "Checking .eml files", i, rows.Count));
            var row = rows[i];
            var full = row.EmlPath is null ? null : workspace.Resolve(row.EmlPath);
            if (full is null || !File.Exists(full)) problems[row.Id] = StoreProblem.Missing;
            else if (row.EmlSha256 is { } sha && EmlFingerprint.Of(full).Sha256 != sha) problems[row.Id] = StoreProblem.Changed;
        }
        // The fingerprint may have been recorded after the damage, so a file that matches it proves nothing next to a missing one.
        foreach (var twin in Twins(c, problems.Where(p => p.Value == StoreProblem.Missing).Select(p => p.Key).ToList()))
            problems.TryAdd(twin, StoreProblem.Suspect);

        var held = problems.Keys.Chunk(500)
            .SelectMany(ids => c.Query<long>($"SELECT e.id FROM emails e WHERE e.id IN @ids AND {Repository.HeldSql}", new { ids })).ToHashSet();
        var reachable = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var findings = new List<StoreFinding>();
        var requeue = new List<(long Id, Occurrence From)>();
        foreach (var (id, problem) in problems.OrderBy(p => p.Key))
        {
            var from = c.Query<Occurrence>("""
                SELECT o.source_id, o.source_key, o.folder_path, s.path FROM email_occurrences o JOIN sources s ON s.id=o.source_id
                WHERE o.email_id=@id ORDER BY o.source_id, o.source_key
                """, new { id }).FirstOrDefault(o => reachable.TryGetValue(o.Path, out var ok) ? ok : reachable[o.Path] = File.Exists(o.Path));
            var finding = new StoreFinding(id, problem, held.Contains(id), from?.Path);
            findings.Add(finding);
            if (finding.Repairable) requeue.Add((id, from!));
        }
        if (apply && requeue.Count > 0) Requeue(requeue);
        return new StoreRepairReport(rows.Count, findings, apply ? requeue.Count : 0);
    }

    /// <summary>
    /// Emails that share sender, time, subject and body with one of <paramref name="ids"/> and differ only by attachments
    /// (the variant hash of <see cref="Text.ContentHasher.WithAttachments"/>). Candidates come from one pass over the covering
    /// people index; only those with the same time and subject are read.
    /// </summary>
    private static List<long> Twins(System.Data.IDbConnection c, IReadOnlyList<long> ids)
    {
        if (ids.Count == 0) return [];
        var damaged = ids.Chunk(500).SelectMany(x => c.Query<Twin>(TwinSql, new { ids = x })).ToLookup(t => (t.SentUtc, t.NormalizedSubject));
        var candidates = c.Query<Twin>("SELECT id, sent_utc, normalized_subject FROM emails INDEXED BY ix_emails_people WHERE purged=0", buffered: false)
            .Where(t => damaged.Contains((t.SentUtc, t.NormalizedSubject))).Select(t => t.Id).ToList();
        return candidates.Chunk(500).SelectMany(x => c.Query<Twin>(TwinSql, new { ids = x }))
            .Where(o => damaged[(o.SentUtc, o.NormalizedSubject)]
                .Any(d => Text.ContentHasher.WithAttachments(o.ContentHash, d.AttachmentNames) == d.ContentHash))
            .Select(o => o.Id).ToList();
    }

    private const string TwinSql = "SELECT id, sent_utc, normalized_subject, content_hash, attachment_names FROM emails WHERE id IN @ids";

    /// <summary>
    /// Records the emails as "the .eml could not be written", which a scan already knows how to heal: it reads the item again
    /// and writes the file. The old file stays until the new one replaces it.
    /// </summary>
    private void Requeue(IReadOnlyList<(long Id, Occurrence From)> items)
    {
        repo.Db.Backup("before-repair");
        SqliteBusy.Retry(() =>
        {
            using var c = repo.Db.Open();
            using var tx = c.BeginTransaction(deferred: false);
            var now = DateTime.UtcNow;
            foreach (var (id, from) in items)
            {
                c.Execute("UPDATE emails SET eml_path=NULL, eml_sha256=NULL, eml_size=NULL, eml_hashed_utc=NULL WHERE id=@id", new { id }, tx);
                Repository.UpsertIssue(c, tx, from.SourceId, from.FolderPath, from.SourceKey, "eml", ".eml missing or changed: read again from the source (repair-store)", now);
                c.Execute("UPDATE source_folders SET status='partial' WHERE source_id=@SourceId AND folder_path=@FolderPath", from, tx);
                c.Execute("UPDATE sources SET status='partial' WHERE id=@SourceId", from, tx);
            }
            Repository.Audit(c, tx, "store.repair", "emails", string.Join(",", items.Take(50).Select(i => i.Id)),
                $"{items.Count} email(s): .eml missing or changed, to be read again from the source");
            tx.Commit();
        });
    }
}
