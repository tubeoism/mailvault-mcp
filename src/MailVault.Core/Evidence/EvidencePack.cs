using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using MailVault.Core.Data;

namespace MailVault.Core.Evidence;

public sealed record EvidenceSource(string Pst, string Folder, string SourceKey, DateTime? PstModifiedUtc, long PstSizeBytes);

/// <summary>One email of an evidence pack, as listed in manifest.json.</summary>
public sealed record EvidenceItem(
    long EmailId, long? ThreadId, string File, string Sha256, long Size, string? MessageId, string? InReplyTo, DateTime? SentUtc,
    string From, string To, string Cc, string Subject, IReadOnlyList<string> Attachments, IReadOnlyList<EvidenceSource> Sources,
    string? FingerprintRecordedUtc, string FingerprintCheck);

public sealed record EvidenceMissing(long EmailId, string Subject, string Reason);

public sealed record EvidenceManifest(
    string Format, string CreatedUtc, string CreatedBy, string Tool, string Workspace, string Label, long? HoldId, string? HoldName,
    string? Matter, IReadOnlyList<string> Notes, IReadOnlyList<EvidenceItem> Items, IReadOnlyList<EvidenceMissing> Missing);

public sealed record EvidencePackResult(string Folder, int Emails, int Missing, int ChangedSinceStored, string ManifestSha256);

public sealed record EvidenceCheck(string File, string Problem);

public sealed record EvidenceVerifyResult(bool Ok, bool ManifestIntact, int Checked, IReadOnlyList<EvidenceCheck> Problems, string Folder);

/// <summary>
/// Evidence packs: a folder with byte-identical copies of the stored .eml files, a manifest (JSON + CSV) giving for each
/// email its SHA-256, headers and the .pst/folder/item it was read from, a chain-of-custody note and the SHA-256 of the
/// manifest itself, so anyone can later re-check that nothing was changed (<see cref="Verify"/>).
/// </summary>
public sealed class EvidencePackService(Repository repo, Workspace workspace)
{
    public const string Format = "mailvault-evidence/1";
    public const string ManifestFile = "manifest.json";
    public const string ManifestHashFile = "manifest.json.sha256";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static readonly IReadOnlyList<string> StandardNotes =
    [
        "Each .eml was rebuilt by Mail Vault from the MAPI properties of the Outlook .pst item named in Sources (read-only); it is not the original MIME message as stored on the mail server. The original transport headers, when Outlook kept them, are preserved in the .eml.",
        "Sha256 is the SHA-256 of the exact bytes of the .eml in this pack. FingerprintRecordedUtc is when Mail Vault first recorded that fingerprint in its store; FingerprintCheck compares the store copy with it at export time.",
        "Duplicates were merged when the archive was built: Sources lists every .pst/folder in which the same email was found.",
        "manifest.json.sha256 holds the SHA-256 of manifest.json. Re-check the whole pack with: mailvault-mcp verify-evidence <folder>.",
    ];

    /// <summary>Builds a pack for the emails of a hold and/or the given emails, in a new folder under <paramref name="outputRoot"/>.</summary>
    public EvidencePackResult Export(string outputRoot, string label, long? holdId, IReadOnlyCollection<long>? emailIds,
        IProgress<Ingestion.PipelineProgress>? progress = null, CancellationToken ct = default)
    {
        HoldInfo? hold = holdId is { } h ? new HoldService(repo).Require(h) : null;
        var ids = new List<long>();
        if (hold is not null) ids.AddRange(new HoldService(repo).Emails(hold.Id).Select(e => e.EmailId));
        ids.AddRange(emailIds ?? []);
        ids = ids.Distinct().ToList();
        if (ids.Count == 0) throw new ArgumentException("Nothing to export: the hold is empty and no email ids were given.");
        label = string.IsNullOrWhiteSpace(label) ? hold?.Name ?? "Evidence" : label.Trim();

        var root = Path.GetFullPath(outputRoot);
        WorkspaceGuard.EnsureOutsideSources(root, Sources.SourceList.ProtectedRoots(repo));
        var folder = Path.Combine(root, $"Evidence_{Safe(label)}_{DateTime.Now:yyyyMMdd_HHmmss}");
        var emlDir = Path.Combine(folder, "emails");
        Directory.CreateDirectory(emlDir);

        var items = new List<EvidenceItem>();
        var missing = new List<EvidenceMissing>();
        int changed = 0;
        using var c = repo.Db.Open();
        for (int i = 0; i < ids.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new Ingestion.PipelineProgress("evidence", "Copying emails into the evidence pack", i, ids.Count));
            var e = c.QuerySingleOrDefault<Row>("""
                SELECT id, thread_id, message_id, in_reply_to, sent_utc, sender_name, sender_address, to_list, cc_list, subject,
                       attachment_names, eml_path, purged, eml_sha256, eml_hashed_utc
                FROM emails WHERE id=@id
                """, new { id = ids[i] });
            if (e is null) { missing.Add(new EvidenceMissing(ids[i], "", "Email id not found.")); continue; }
            var stored = e.EmlPath is null ? null : workspace.Resolve(e.EmlPath);
            if (e.Purged || stored is null || !File.Exists(stored))
            {
                missing.Add(new EvidenceMissing(e.Id, e.Subject, e.Purged ? "Purged from the workspace store." : "The .eml file is missing from the store."));
                continue;
            }
            var name = $"{e.SentUtc:yyyy-MM-dd}_E{e.Id}.eml";
            var target = Path.Combine(emlDir, name);
            File.Copy(stored, target, overwrite: false);
            var fp = EmlFingerprint.Of(target);
            string check;
            var recorded = e.EmlHashedUtc;
            if (e.EmlSha256 is null)
            {
                c.Execute("UPDATE emails SET eml_sha256=@Sha256, eml_size=@Size, eml_hashed_utc=@now WHERE id=@id AND eml_sha256 IS NULL",
                    new { fp.Sha256, fp.Size, now = DateTime.UtcNow, id = e.Id });
                check = "first recorded at this export";
                recorded = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            }
            else if (e.EmlSha256 == fp.Sha256) check = "matches the fingerprint recorded in the store";
            else { check = "DIFFERS from the fingerprint recorded in the store: the store copy changed after it was written"; changed++; }
            var sources = c.Query<EvidenceSource>("""
                SELECT s.path AS pst, o.folder_path AS folder, o.source_key AS sourcekey, s.modified_utc AS pstmodifiedutc, s.size_bytes AS pstsizebytes
                FROM email_occurrences o JOIN sources s ON s.id=o.source_id WHERE o.email_id=@id ORDER BY s.path, o.folder_path
                """, new { id = e.Id }).ToList();
            items.Add(new EvidenceItem(e.Id, e.ThreadId, "emails/" + name, fp.Sha256, fp.Size, e.MessageId, e.InReplyTo, e.SentUtc,
                string.IsNullOrWhiteSpace(e.SenderName) ? e.SenderAddress ?? "" : $"{e.SenderName} <{e.SenderAddress}>",
                e.ToList ?? "", e.CcList ?? "", e.Subject,
                (e.AttachmentNames ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                sources, recorded, check));
        }
        items.Sort((a, b) => Nullable.Compare(a.SentUtc, b.SentUtc) is var r && r != 0 ? r : a.EmailId.CompareTo(b.EmailId));

        var tool = "Mail Vault " + (typeof(EvidencePackService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?");
        var manifest = new EvidenceManifest(Format, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture), Repository.Actor, tool,
            workspace.Root, label, hold?.Id, hold?.Name, hold?.Matter, StandardNotes, items, missing);
        var manifestPath = Path.Combine(folder, ManifestFile);
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, Json), new UTF8Encoding(false));
        var manifestHash = EmlFingerprint.Of(manifestPath).Sha256;
        File.WriteAllText(Path.Combine(folder, ManifestHashFile), $"{manifestHash}  {ManifestFile}\n", new UTF8Encoding(false));
        WriteCsv(Path.Combine(folder, "manifest.csv"), items);
        WriteCustody(Path.Combine(folder, "chain_of_custody.txt"), manifest, manifestHash);

        repo.RecordAudit("evidence.export", hold is null ? "emails" : "hold", hold?.Id.ToString(CultureInfo.InvariantCulture) ?? "",
            $"{folder} — {items.Count} email(s), {missing.Count} missing, manifest sha256 {manifestHash}");
        return new EvidencePackResult(folder, items.Count, missing.Count, changed, manifestHash);
    }

    /// <summary>Re-checks a pack: the manifest against its recorded hash and every listed .eml against its SHA-256.</summary>
    public static EvidenceVerifyResult Verify(string folder)
    {
        folder = Path.GetFullPath(folder);
        var problems = new List<EvidenceCheck>();
        var manifestPath = Path.Combine(folder, ManifestFile);
        if (!File.Exists(manifestPath)) throw new ArgumentException($"No {ManifestFile} in {folder}: not a Mail Vault evidence pack.");
        var manifestIntact = false;
        var hashFile = Path.Combine(folder, ManifestHashFile);
        if (!File.Exists(hashFile)) problems.Add(new EvidenceCheck(ManifestHashFile, "missing"));
        else
        {
            var expected = File.ReadAllText(hashFile).Split(' ', 2)[0].Trim();
            manifestIntact = expected == EmlFingerprint.Of(manifestPath).Sha256;
            if (!manifestIntact) problems.Add(new EvidenceCheck(ManifestFile, "changed: its SHA-256 differs from manifest.json.sha256"));
        }
        EvidenceManifest manifest;
        try { manifest = JsonSerializer.Deserialize<EvidenceManifest>(File.ReadAllText(manifestPath), Json) ?? throw new JsonException("empty"); }
        catch (JsonException ex) { throw new ArgumentException($"{ManifestFile} cannot be read: {ex.Message}"); }
        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var it in manifest.Items)
        {
            listed.Add(it.File.Replace('/', Path.DirectorySeparatorChar));
            var path = Path.GetFullPath(Path.Combine(folder, it.File.Replace('/', Path.DirectorySeparatorChar)));
            if (!WorkspaceGuard.IsInside(path, folder)) { problems.Add(new EvidenceCheck(it.File, "outside the pack folder")); continue; }
            if (!File.Exists(path)) { problems.Add(new EvidenceCheck(it.File, "missing")); continue; }
            if (EmlFingerprint.Of(path).Sha256 != it.Sha256) problems.Add(new EvidenceCheck(it.File, "changed: SHA-256 differs from the manifest"));
        }
        var emlDir = Path.Combine(folder, "emails");
        if (Directory.Exists(emlDir))
            foreach (var f in Directory.GetFiles(emlDir))
            {
                var rel = Path.GetRelativePath(folder, f);
                if (!listed.Contains(rel)) problems.Add(new EvidenceCheck(rel.Replace('\\', '/'), "not listed in the manifest (added after export)"));
            }
        return new EvidenceVerifyResult(problems.Count == 0, manifestIntact, manifest.Items.Count, problems, folder);
    }

    private static void WriteCsv(string path, IReadOnlyList<EvidenceItem> items)
    {
        // a cell starting with = + - @ (e.g. a subject written by an outsider) would run as a formula when opened in Excel
        static string Q(string? s)
        {
            var t = (s ?? "").Replace("\r", " ").Replace("\n", " ");
            if (t.AsSpan().TrimStart() is ['=' or '+' or '-' or '@', ..]) t = "'" + t;   // leading blanks do not disarm it
            return "\"" + t.Replace("\"", "\"\"") + "\"";
        }
        var sb = new StringBuilder("EmailId,ThreadId,File,Sha256,Size,SentUtc,From,To,Cc,Subject,MessageId,Attachments,Sources,FingerprintCheck\r\n");
        foreach (var i in items)
            sb.Append(i.EmailId).Append(',').Append(i.ThreadId).Append(',').Append(Q(i.File)).Append(',').Append(i.Sha256).Append(',')
              .Append(i.Size).Append(',').Append(Q(i.SentUtc?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))).Append(',')
              .Append(Q(i.From)).Append(',').Append(Q(i.To)).Append(',').Append(Q(i.Cc)).Append(',').Append(Q(i.Subject)).Append(',')
              .Append(Q(i.MessageId)).Append(',').Append(Q(string.Join("; ", i.Attachments))).Append(',')
              .Append(Q(string.Join(" | ", i.Sources.Select(s => $"{s.Pst} > {s.Folder} [{s.SourceKey}]"))))
              .Append(',').Append(Q(i.FingerprintCheck)).Append("\r\n");
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));   // BOM: opens correctly in Excel
    }

    private static void WriteCustody(string path, EvidenceManifest m, string manifestHash)
    {
        var sb = new StringBuilder();
        sb.AppendLine("CHAIN OF CUSTODY — Mail Vault evidence pack");
        sb.AppendLine(new string('=', 60));
        sb.AppendLine($"Label:          {m.Label}");
        if (m.HoldName is not null) sb.AppendLine($"Legal hold:     #{m.HoldId} {m.HoldName}" + (m.Matter is null ? "" : $" — {m.Matter}"));
        sb.AppendLine($"Exported (UTC): {m.CreatedUtc}");
        sb.AppendLine($"Exported by:    {m.CreatedBy} on {Environment.MachineName}");
        sb.AppendLine($"Tool:           {m.Tool}");
        sb.AppendLine($"Workspace:      {m.Workspace}");
        sb.AppendLine($"Emails:         {m.Items.Count} copied, {m.Missing.Count} not available");
        sb.AppendLine($"manifest.json SHA-256: {manifestHash}");
        sb.AppendLine();
        sb.AppendLine("Source files (.pst, opened read-only):");
        foreach (var s in m.Items.SelectMany(i => i.Sources).DistinctBy(s => s.Pst))
            sb.AppendLine($"  {s.Pst}  ({s.PstSizeBytes:N0} bytes, modified {s.PstModifiedUtc:yyyy-MM-dd HH:mm} UTC at scan time)");
        sb.AppendLine();
        sb.AppendLine("Notes:");
        foreach (var n in m.Notes) sb.AppendLine("  - " + n);
        if (m.Missing.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Not included:");
            foreach (var x in m.Missing) sb.AppendLine($"  E{x.EmailId} {x.Subject} — {x.Reason}");
        }
        sb.AppendLine();
        sb.AppendLine("Handover log (fill in by hand):");
        sb.AppendLine("  Date/time | From | To | Medium | Signature");
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
    }

    private static string Safe(string s)
    {
        var chars = s.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_').ToArray();
        var r = new string(chars).Trim('_');
        return r.Length > 60 ? r[..60] : r.Length == 0 ? "Evidence" : r;
    }

    private sealed class Row
    {
        public long Id { get; set; }
        public long? ThreadId { get; set; }
        public string? MessageId { get; set; }
        public string? InReplyTo { get; set; }
        public DateTime? SentUtc { get; set; }
        public string? SenderName { get; set; }
        public string? SenderAddress { get; set; }
        public string? ToList { get; set; }
        public string? CcList { get; set; }
        public string Subject { get; set; } = "";
        public string? AttachmentNames { get; set; }
        public string? EmlPath { get; set; }
        public bool Purged { get; set; }
        public string? EmlSha256 { get; set; }
        public string? EmlHashedUtc { get; set; }
    }
}
