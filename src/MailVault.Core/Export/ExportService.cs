using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using Dapper;
using MimeKit;
using MailVault.Core.Analysis;
using MailVault.Core.Data;
using MailVault.Core.Domain;
using MailVault.Core.Ingestion;

namespace MailVault.Core.Export;

/// <param name="Scope">Branches of the classification tree to export (folders and both Excel reports); null = everything.</param>
public sealed record ExportOptions(string OutputRoot, bool ExtractAttachments = true, bool IncludePending = false,
    IReadOnlyList<ExportScopeItem>? Scope = null);

/// <param name="AttachmentErrors">Attachments that could not be saved next to their .eml (which still holds them); details in the log.</param>
public sealed record ExportSummary(int Threads, int KeptEmails, int DeletedEmails, int PendingEmails, string CatalogPath, string AuditPath, string OutputRoot,
    int AttachmentErrors = 0);

/// <summary>Outcome of a purge: emails removed, and emails whose .eml could not be deleted (left as they were, retried next time).</summary>
public sealed record PurgeResult(int Purged, int Failed);

/// <summary>Stage 4: curated folder export, Email_Catalog.xlsx and Disposition_Audit_Log.xlsx, plus workspace purge.</summary>
public sealed partial class ExportService(Repository repo, Workspace workspace)
{
    private const int ExcelMaxRows = 1_000_000;
    private const int ExcelMaxCell = 32_000;

    private sealed class CatalogRow
    {
        public long ThreadId { get; set; }
        public long EmailId { get; set; }
        public DateTime? SentUtc { get; set; }
        public int Group { get; set; }
        public string? ClientName { get; set; }
        public string? ProjectName { get; set; }
        public string? InternalTopic { get; set; }
        public string? ProjectKind { get; set; }
        public string Subject { get; set; } = "";
        public string? SenderName { get; set; }
        public string? SenderAddress { get; set; }
        public string ToList { get; set; } = "";
        public string CcList { get; set; } = "";
        public int AttachmentCount { get; set; }
        public int? RetentionScore { get; set; }
        public int? AiDisposition { get; set; }
        public int? OverrideDisposition { get; set; }
        public int? RuleDisposition { get; set; }
        public string? Rationale { get; set; }
        public string? ProblemContext { get; set; }

        public string GroupName => ((ThreadGroup)Group).ToString().ToUpperInvariant();
        public string EntityName => (ThreadGroup)Group switch
        {
            ThreadGroup.Client => ClientName ?? "",
            ThreadGroup.Project => ProjectKind == "oneoff" && !string.IsNullOrWhiteSpace(ClientName)
                ? $"{ProjectName} (KH: {ClientName})" : ProjectName ?? "",
            ThreadGroup.Internal => InternalTopic ?? Classification.ThreadClassifier.DefaultInternalTopic,
            _ => "",
        };
        public string Disposition => (OverrideDisposition ?? RuleDisposition ?? AiDisposition) switch
        {
            0 => "KEEP",
            1 => "DELETE",
            _ => "PENDING",
        };
    }

    public ExportSummary Export(ExportOptions options, IProgress<PipelineProgress>? progress, CancellationToken ct)
    {
        WorkspaceGuard.EnsureOutsideSources(options.OutputRoot, Sources.SourceList.ProtectedRoots(repo));
        Directory.CreateDirectory(options.OutputRoot);

        int threads = 0, kept = 0, deleted = 0, pending = 0, attachmentErrors = 0;
        using var c = repo.Db.Open();
        var allThreads = c.Query<ThreadRecord>("SELECT * FROM threads ORDER BY \"group\", id")
            .Where(t => ExportScopeItem.InScope(t, options.Scope)).ToList();
        var inScope = options.Scope is null ? null : allThreads.Select(t => t.Id).ToHashSet();
        int i = 0;
        foreach (var t in allThreads)
        {
            ct.ThrowIfCancellationRequested();
            if (++i % 200 == 0) progress?.Report(new PipelineProgress("export", "Đang xuất thư mục…", i, allThreads.Count));
            var items = repo.GetThreadEmailsWithAssessmentsInternal(t.Id, c);
            var keep = items.Where(x => x.Assessment?.EffectiveDisposition == Domain.Disposition.Keep
                                        || (options.IncludePending && x.Assessment is null)).ToList();
            kept += items.Count(x => x.Assessment?.EffectiveDisposition == Domain.Disposition.Keep);
            deleted += items.Count(x => x.Assessment?.EffectiveDisposition == Domain.Disposition.Delete);
            pending += items.Count(x => x.Assessment is null);
            if (keep.Count == 0) continue;
            threads++;
            attachmentErrors += ExportThread(options, t, items, keep);
        }

        progress?.Report(new PipelineProgress("export", "Đang tạo báo cáo Excel…", allThreads.Count, allThreads.Count));
        var rows = c.Query<CatalogRow>("""
            SELECT e.thread_id, e.id AS email_id, e.sent_utc, t."group", t.client_name, t.project_name, t.internal_topic, t.project_kind,
                   e.subject, e.sender_name, e.sender_address, e.to_list, e.cc_list, e.attachment_count,
                   a.retention_score, a.ai_disposition, a.rule_disposition, a.override_disposition, a.rationale, t.problem_context
            FROM emails e JOIN threads t ON t.id=e.thread_id LEFT JOIN assessments a ON a.email_id=e.id
            WHERE e.purged=0
            ORDER BY t."group", t.id, e.sent_utc, e.id
            """, buffered: false);
        var catalogPath = Path.Combine(options.OutputRoot, "Email_Catalog.xlsx");
        var auditPath = Path.Combine(options.OutputRoot, "Disposition_Audit_Log.xlsx");
        WriteWorkbooks(inScope is null ? rows : rows.Where(r => inScope.Contains(r.ThreadId)), catalogPath, auditPath);
        return new ExportSummary(threads, kept, deleted, pending, catalogPath, auditPath, options.OutputRoot, attachmentErrors);
    }

    /// <summary>Writes one thread; returns how many attachments could not be saved separately.</summary>
    private int ExportThread(ExportOptions options, ThreadRecord t, IReadOnlyList<EmailWithAssessment> all, IReadOnlyList<EmailWithAssessment> keep)
    {
        var date = (t.FirstSentUtc ?? keep[0].Email.SentUtc)?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "0000-00-00";
        var folderName = $"{date}_{Sanitize(Text.SubjectNormalizer.Normalize(t.Subject) is { Length: > 0 } ? t.Subject : "no-subject", 60)}_{t.Id}";
        var dir = Path.Combine([options.OutputRoot, t.Group.ToString().ToUpperInvariant(),
            .. t.EntityFolders.Select(f => Sanitize(f, 60)), folderName]);
        Directory.CreateDirectory(dir);

        var errors = 0;
        foreach (var x in keep)
        {
            var e = x.Email;
            if (e.EmlPath is null) continue;
            var src = workspace.Resolve(e.EmlPath);
            if (!File.Exists(src)) continue;
            var baseName = $"{e.SentUtc?.ToString("yyyy-MM-dd_HHmm", CultureInfo.InvariantCulture) ?? "nodate"}_{Sanitize(e.SenderName ?? e.SenderAddress ?? "unknown", 30)}_{e.Id}";
            File.Copy(src, Path.Combine(dir, baseName + ".eml"), overwrite: true);
            if (options.ExtractAttachments && e.AttachmentCount > 0) errors += ExtractAttachments(e.Id, src, Path.Combine(dir, "attachments", baseName));
        }
        File.WriteAllText(Path.Combine(dir, "Thread_Digest.md"), BuildDigest(t, all), new UTF8Encoding(false));
        return errors;
    }

    internal static string BuildDigest(ThreadRecord t, IReadOnlyList<EmailWithAssessment> all)
    {
        var sb = new StringBuilder();
        sb.Append("# ").AppendLine(t.Subject.Length > 0 ? t.Subject : "(no subject)");
        sb.AppendLine();
        sb.AppendLine($"- **Nhóm / Group:** {t.Group.ToString().ToUpperInvariant()} — {t.EntityName}");
        if (t.Group == ThreadGroup.Client && !string.IsNullOrEmpty(t.ProjectName)) sb.AppendLine($"- **Dự án / Project:** {t.ProjectName}");
        if (t.Group == ThreadGroup.Project && !string.IsNullOrEmpty(t.ClientName)) sb.AppendLine($"- **Khách hàng / Client:** {t.ClientName}");
        if (t.IsManuallyClassified) sb.AppendLine($"- **Phân nhóm thủ công / Manual classification:** {t.ClassOverrideNote}");
        sb.AppendLine($"- **Thời gian / Period:** {Fmt(t.FirstSentUtc)} → {Fmt(t.LastSentUtc)} ({t.EmailCount} email)");
        sb.AppendLine($"- **Thread ID:** {t.Id}" + (t.AnalysisModel is null ? "" : $" · AI: {t.AnalysisModel}"));
        sb.AppendLine();
        sb.AppendLine("## Bối cảnh vấn đề / Problem Context");
        sb.AppendLine();
        sb.AppendLine(string.IsNullOrWhiteSpace(t.ProblemContext) ? "_Chưa phân tích / Not analysed._" : t.ProblemContext);
        sb.AppendLine();
        sb.AppendLine("## Trao đổi chuyên môn / Professional Exchange");
        sb.AppendLine();
        foreach (var b in AnalysisValidator.ParseExchange(t.ProfessionalExchangeJson)) sb.Append("- ").AppendLine(b);
        sb.AppendLine();
        sb.AppendLine("## Email");
        sb.AppendLine();
        sb.AppendLine("| Ngày | Người gửi | Điểm | Quyết định | Lý do |");
        sb.AppendLine("|---|---|---|---|---|");
        foreach (var x in all)
        {
            var a = x.Assessment;
            var disp = a is null ? "PENDING" : a.EffectiveDisposition == Domain.Disposition.Keep ? "KEEP" : "DELETE";
            if (a?.OverrideDisposition is not null) disp += " (thủ công)";
            sb.AppendLine($"| {Fmt(x.Email.SentUtc)} | {Md(x.Email.SenderName ?? x.Email.SenderAddress)} | {a?.RetentionScore.ToString(CultureInfo.InvariantCulture) ?? "-"} | {disp} | {Md(a?.Rationale)} |");
        }
        sb.AppendLine();
        foreach (var x in all.Where(x => x.Assessment?.EffectiveDisposition != Domain.Disposition.Delete))
        {
            var e = x.Email;
            sb.AppendLine($"### {Fmt(e.SentUtc)} — {e.SenderName ?? e.SenderAddress}");
            sb.AppendLine();
            if (e.AttachmentNames.Length > 0) sb.AppendLine($"_Đính kèm: {e.AttachmentNames}_").AppendLine();
            foreach (var line in (e.BodyDelta.Length > 0 ? e.BodyDelta : "(không có nội dung mới)").Split('\n'))
                sb.Append("> ").AppendLine(line);
            sb.AppendLine();
        }
        return sb.ToString();
    }

    /// <summary>
    /// Saves the attachments of a stored email as files. One that fails is logged and counted, and the others are still saved;
    /// a file cut short is removed, so what is in the folder is complete.
    /// </summary>
    private int ExtractAttachments(long emailId, string emlPath, string targetDir)
    {
        var errors = 0;
        void Failed(string what, Exception ex)
        {
            errors++;
            workspace.Log("export", $"email {emailId}, {what}: {ex.Message}");
        }
        void Save(int n, string name, Action<Stream> write)
        {
            string? path = null;
            try
            {
                Directory.CreateDirectory(targetDir);
                path = UniquePath(Path.Combine(targetDir, name));
                using (var fs = File.Create(path)) write(fs);
                MarkFromInternet(path);
            }
            catch (Exception ex) when (ex is IOException or FormatException or UnauthorizedAccessException)
            {
                Failed($"attachment {n}", ex);
                try { if (path is not null) File.Delete(path); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { workspace.Log("export", $"email {emailId}: {e.Message}"); }
            }
        }
        try
        {
            using var stream = File.OpenRead(emlPath);
            var msg = MimeMessage.Load(stream, persistent: true);   // attachments are decoded straight from the file
            var n = 0;
            foreach (var part in msg.Attachments)
            {
                n++;
                if (part is MimePart mp) Save(n, Sanitize(mp.FileName ?? "attachment", 80, keepExtension: true), fs => mp.Content?.DecodeTo(fs));
                else if (part is MessagePart msgPart && msgPart.Message is { } inner) Save(n, Sanitize(inner.Subject ?? "message", 60) + ".eml", fs => inner.WriteTo(fs));
            }
        }
        catch (Exception ex) when (ex is IOException or FormatException or UnauthorizedAccessException) { Failed("attachments not read", ex); }
        return errors;
    }

    private static void WriteWorkbooks(IEnumerable<CatalogRow> rows, string catalogPath, string auditPath)
    {
        using var catalog = new XLWorkbook();
        using var audit = new XLWorkbook();
        string[] catHeaders = ["ThreadId", "EmailId", "SentDate", "Group", "EntityName", "ClientName", "ProjectName", "ProjectKind", "Subject", "Sender", "Recipients", "AttachmentCount", "RetentionScore", "Disposition", "Summary"];
        string[] audHeaders = ["ThreadId", "EmailId", "SentDate", "Group", "EntityName", "ClientName", "ProjectName", "ProjectKind", "Subject", "Sender", "RetentionScore", "AiDisposition", "ManualOverride", "Rationale"];
        IXLWorksheet? cs = null, auds = null;
        int cr = 0, ar = 0, cSheet = 0, aSheet = 0;
        long lastSummaryThread = -1;

        foreach (var r in rows)
        {
            if (cs is null || cr > ExcelMaxRows) { cs = NewSheet(catalog, "Catalog", ++cSheet, catHeaders); cr = 2; }
            var sender = string.IsNullOrEmpty(r.SenderAddress) ? r.SenderName ?? "" : $"{r.SenderName} <{r.SenderAddress}>";
            var recipients = string.Join("; ", new[] { r.ToList, r.CcList }.Where(s => s.Length > 0));
            // Summary only on the first row of each thread to keep the file small.
            var summary = r.ThreadId != lastSummaryThread ? r.ProblemContext ?? "" : "";
            lastSummaryThread = r.ThreadId;
            cs.Cell(cr, 1).Value = r.ThreadId;
            cs.Cell(cr, 2).Value = r.EmailId;
            if (r.SentUtc is { } d) cs.Cell(cr, 3).Value = d;
            cs.Cell(cr, 4).Value = r.GroupName;
            cs.Cell(cr, 5).Value = Cell(r.EntityName);
            cs.Cell(cr, 6).Value = Cell(r.ClientName ?? "");
            cs.Cell(cr, 7).Value = Cell(r.ProjectName ?? "");
            cs.Cell(cr, 8).Value = r.ProjectKind ?? "";
            cs.Cell(cr, 9).Value = Cell(r.Subject);
            cs.Cell(cr, 10).Value = Cell(sender);
            cs.Cell(cr, 11).Value = Cell(recipients);
            cs.Cell(cr, 12).Value = r.AttachmentCount;
            if (r.RetentionScore is { } s) cs.Cell(cr, 13).Value = s;
            cs.Cell(cr, 14).Value = r.Disposition;
            cs.Cell(cr, 15).Value = Cell(summary);
            cr++;

            if (r.Disposition == "DELETE")
            {
                if (auds is null || ar > ExcelMaxRows) { auds = NewSheet(audit, "DeleteLog", ++aSheet, audHeaders); ar = 2; }
                auds.Cell(ar, 1).Value = r.ThreadId;
                auds.Cell(ar, 2).Value = r.EmailId;
                if (r.SentUtc is { } d2) auds.Cell(ar, 3).Value = d2;
                auds.Cell(ar, 4).Value = r.GroupName;
                auds.Cell(ar, 5).Value = Cell(r.EntityName);
                auds.Cell(ar, 6).Value = Cell(r.ClientName ?? "");
                auds.Cell(ar, 7).Value = Cell(r.ProjectName ?? "");
                auds.Cell(ar, 8).Value = r.ProjectKind ?? "";
                auds.Cell(ar, 9).Value = Cell(r.Subject);
                auds.Cell(ar, 10).Value = Cell(sender);
                if (r.RetentionScore is { } s2) auds.Cell(ar, 11).Value = s2;
                auds.Cell(ar, 12).Value = r.AiDisposition == 1 ? "DELETE" : "KEEP";
                auds.Cell(ar, 13).Value = r.OverrideDisposition is null ? "" : "Yes";
                auds.Cell(ar, 14).Value = Cell(r.Rationale ?? "");
                ar++;
            }
        }
        cs ??= NewSheet(catalog, "Catalog", 1, catHeaders);
        auds ??= NewSheet(audit, "DeleteLog", 1, audHeaders);
        foreach (var ws in catalog.Worksheets.Concat(audit.Worksheets)) Finish(ws);
        catalog.SaveAs(catalogPath);
        audit.SaveAs(auditPath);
    }

    private static IXLWorksheet NewSheet(XLWorkbook wb, string name, int index, string[] headers)
    {
        var ws = wb.Worksheets.Add(index == 1 ? name : $"{name}_{index}");
        for (int i = 0; i < headers.Length; i++) ws.Cell(1, i + 1).Value = headers[i];
        var header = ws.Range(1, 1, 1, headers.Length);
        header.Style.Font.Bold = true;
        header.Style.Fill.BackgroundColor = XLColor.FromHtml("#1F4E79");
        header.Style.Font.FontColor = XLColor.White;
        ws.SheetView.FreezeRows(1);
        return ws;
    }

    private static void Finish(IXLWorksheet ws)
    {
        var used = ws.RangeUsed();
        if (used is null) return;
        used.SetAutoFilter();
        ws.Column(3).Style.DateFormat.Format = "yyyy-mm-dd hh:mm";
        foreach (var col in ws.ColumnsUsed()) col.Width = Math.Min(60, Math.Max(10, col.FirstCell().GetString().Length + 4));
        ws.Column(3).Width = 17;
    }

    private static string Cell(string s) => s.Length > ExcelMaxCell ? s[..ExcelMaxCell] + "…" : s;

    // ------------------------------------------------------------------ purge
    /// <summary>
    /// Removes the workspace copies (.eml) of emails whose effective disposition is DELETE. Only ever touches files
    /// inside the workspace store; the source .pst files are never modified.
    /// </summary>
    /// <param name="only">When given, purge at most these emails (the set the user approved in a preview). Every email is
    /// re-checked in the purge transaction, so one that is no longer DELETE or came under a legal hold since is skipped.</param>
    public PurgeResult PurgeDeleted(IReadOnlyCollection<long>? only = null)
    {
        using var perfScope = Diagnostics.Perf.Measure("ExportService.PurgeDeleted");
        if (!Setup.WorkspaceSettings.GetBool(repo, Setup.WorkspaceSettings.PurgeEnabled))
            throw new InvalidOperationException("Purge is disabled by the retention policy (retention.purge_enabled=false): DELETE emails stay in the store as a cold tier.");
        var ids = repo.GetDeletedEmails().Select(i => i.Id);
        if (only is not null) ids = ids.Where(new HashSet<long>(only).Contains);
        var todo = ids.ToList();
        if (todo.Count == 0) return new PurgeResult(0, 0);
        repo.Db.Backup("before-purge");          // the decisions behind a purge can always be restored
        var store = workspace.StoreRoot;
        int purged = 0, failed = 0;
        try
        {
            foreach (var batch in todo.Chunk(PurgeBatchSize))
            {
                var (p, f) = repo.PurgeBatch(batch, path => DeleteStoreFile(path, store));
                purged += p;
                failed += f;
            }
        }
        finally { repo.DeleteUnusedAttachmentTexts(); }   // also for the batches done before a failure
        return new PurgeResult(purged, failed);
    }

    /// <summary>Emails per write transaction: files are deleted inside it, so a batch must not keep other writers waiting.</summary>
    internal const int PurgeBatchSize = 100;

    /// <summary>True when the .eml is gone afterwards (deleted now or already missing). Never deletes outside the store.</summary>
    private bool DeleteStoreFile(string? path, string store)
    {
        if (path is null) return true;
        var full = workspace.Resolve(path);
        if (!WorkspaceGuard.IsInside(full, store)) return false;
        try
        {
            if (File.Exists(full)) File.Delete(full);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // ------------------------------------------------------------------ helpers
    [GeneratedRegex(@"[\\/:*?""<>|\x00-\x1F]+")]
    private static partial Regex InvalidChars();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(\.|$)", RegexOptions.IgnoreCase)]
    private static partial Regex ReservedName();

    /// <summary>
    /// Marks a file taken from an email as downloaded from the Internet (Mark of the Web, NTFS stream Zone.Identifier), so
    /// Windows and Office warn before running or editing it — the same protection the attachment had in Outlook.
    /// </summary>
    internal static void MarkFromInternet(string path)
    {
        try { File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { }   // e.g. FAT/exFAT
    }

    internal static string Sanitize(string? s, int max, bool keepExtension = false)
    {
        var t = Spaces().Replace(InvalidChars().Replace(Text.TextNormalizer.Nfc(s), " "), " ").Trim().Trim('.');
        if (t.Length == 0) t = "_";
        if (ReservedName().IsMatch(t)) t = "_" + t;   // CON, NUL, COM1… open a device instead of a file on Windows
        if (t.Length <= max) return t;
        if (keepExtension)
        {
            var ext = Path.GetExtension(t);
            if (ext.Length is > 0 and < 10) return t[..(max - ext.Length)].TrimEnd() + ext;
        }
        return t[..max].TrimEnd();
    }

    private static string UniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (int i = 2; ; i++)
        {
            var p = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(p)) return p;
        }
    }

    private static string Fmt(DateTime? d) => d?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "?";
    private static string Md(string? s) => (s ?? "").Replace("|", "\\|").Replace("\n", " ");
}
