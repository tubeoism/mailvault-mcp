using System.Security.Cryptography;
using Dapper;
using MailVault.Core.Data;

namespace MailVault.Core.Evidence;

/// <summary>SHA-256 of the exact bytes of a file (lower-case hex) and its size.</summary>
public sealed record EmlFingerprint(string Sha256, long Size)
{
    public static EmlFingerprint Of(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        return new EmlFingerprint(Convert.ToHexStringLower(SHA256.HashData(fs)), fs.Length);
    }
}

public sealed record FingerprintReport(int Hashed, int Verified, int Missing, IReadOnlyList<long> Changed, IReadOnlyList<long> MissingIds);

/// <summary>
/// Records the byte fingerprint of stored .eml files that do not have one yet (written before fingerprints existed) and,
/// optionally, re-checks the recorded ones: a changed file means the store was modified after it was written.
/// </summary>
public sealed class FingerprintService(Repository repo, Workspace workspace)
{
    public FingerprintReport Run(bool verifyExisting, IProgress<Ingestion.PipelineProgress>? progress = null, CancellationToken ct = default)
    {
        List<(long Id, string Path, string? Sha)> rows;
        using (var c = repo.Db.Open())
            rows = c.Query<(long, string, string?)>(
                "SELECT id, eml_path, eml_sha256 FROM emails WHERE purged=0 AND eml_path IS NOT NULL" + (verifyExisting ? "" : " AND eml_sha256 IS NULL"))
                .ToList();
        int hashed = 0, verified = 0;
        var changed = new List<long>();
        var missing = new List<long>();
        var pending = new List<(long Id, EmlFingerprint Fp)>();
        void Flush()
        {
            if (pending.Count == 0) return;
            using var c = repo.Db.Open();
            using var tx = c.BeginTransaction();
            c.Execute("UPDATE emails SET eml_sha256=@Sha256, eml_size=@Size, eml_hashed_utc=@now WHERE id=@Id AND eml_sha256 IS NULL",
                pending.Select(p => new { p.Id, p.Fp.Sha256, p.Fp.Size, now = DateTime.UtcNow }), tx);
            tx.Commit();
            pending.Clear();
        }
        for (int i = 0; i < rows.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (id, rel, sha) = rows[i];
            var full = workspace.Resolve(rel);
            if (!File.Exists(full)) { missing.Add(id); continue; }
            var fp = EmlFingerprint.Of(full);
            if (sha is null) { pending.Add((id, fp)); hashed++; }
            else if (sha == fp.Sha256) verified++;
            else changed.Add(id);
            if (pending.Count >= 500) Flush();
            if (i % 500 == 0) progress?.Report(new Ingestion.PipelineProgress("fingerprint", "Fingerprinting .eml files", i, rows.Count));
        }
        Flush();
        repo.RecordAudit("evidence.fingerprint", "store", "",
            $"hashed {hashed}, verified {verified}, changed {changed.Count}, missing {missing.Count}");
        return new FingerprintReport(hashed, verified, missing.Count, changed.Take(200).ToList(), missing.Take(200).ToList());
    }
}
