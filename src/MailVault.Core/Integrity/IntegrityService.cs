using ClosedXML.Excel;
using Dapper;
using MailVault.Core.Data;
using MailVault.Core.Ingestion;

namespace MailVault.Core.Integrity;

public enum CheckSeverity { Info, Warning, Error }

/// <summary>Reconciliation of one PST folder: every item counted by the PST must be an email, a non-email item or an issue.</summary>
public sealed class FolderReconciliation
{
    public long SourceId { get; set; }
    public string SourcePath { get; set; } = "";
    public string FolderPath { get; set; } = "";
    public string Status { get; set; } = "";
    /// <summary>Item count reported by the PST at the last scan (-1 = unknown, scanned by an older version).</summary>
    public long PstItemCount { get; set; }
    /// <summary>Item count read from the PST now (only with a live check; -1 = not checked).</summary>
    public long LiveItemCount { get; set; } = -1;
    public long Emails { get; set; }
    public long Skipped { get; set; }
    public long OpenIssues { get; set; }
    public DateTime? LastScanUtc { get; set; }

    public long ExpectedCount => LiveItemCount >= 0 ? LiveItemCount : PstItemCount;
    /// <summary>Items of the PST that are neither stored, skipped on record, nor an open issue (null = cannot tell).</summary>
    public long? Unaccounted => ExpectedCount < 0 ? null : ExpectedCount - Emails - Skipped - OpenIssues;
}

public sealed record IntegrityCheck(string Code, CheckSeverity Severity, long Count, string Description);

/// <summary>One concrete finding behind a check (an email, a thread, a folder…).</summary>
public sealed record IntegrityFinding(string Code, string Reference, string Detail);

public sealed class IntegrityReport
{
    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
    public List<FolderReconciliation> Folders { get; } = [];
    public List<IngestIssue> Issues { get; } = [];
    public List<IntegrityCheck> Checks { get; } = [];
    public List<IntegrityFinding> Findings { get; } = [];
    public bool LiveChecked { get; set; }

    /// <summary>True when no warning or error check has findings.</summary>
    public bool IsClean => Checks.All(c => c.Count == 0 || c.Severity == CheckSeverity.Info);
}

public sealed record IntegrityOptions(bool CheckEmlFiles = true, bool LiveSources = false, int MaxFindingsPerCheck = 5_000);

/// <summary>
/// Verifies that the workspace is complete and consistent: source ↔ DB reconciliation, the .eml store, threading,
/// classification and AI coverage. Read-only — sources are opened read-only, nothing is written to the DB.
/// </summary>
public sealed class IntegrityService(Repository repo, Workspace workspace, IMailSourceFactory? sources = null)
{
    public IntegrityReport Run(IntegrityOptions options, IProgress<PipelineProgress>? progress = null, CancellationToken ct = default)
    {
        var report = new IntegrityReport { LiveChecked = options.LiveSources && sources is not null };
        using var c = repo.Db.Open();

        progress?.Report(new PipelineProgress("verify", "Sources", 0, 0));
        report.Folders.AddRange(c.Query<FolderReconciliation>("""
            SELECT f.source_id, s.path AS source_path, f.folder_path, f.status, f.pst_item_count, f.last_scan_utc,
                   (SELECT COUNT(*) FROM email_occurrences o WHERE o.source_id=f.source_id AND o.folder_path=f.folder_path) AS emails,
                   (SELECT COUNT(*) FROM source_skips k WHERE k.source_id=f.source_id AND k.folder_path=f.folder_path) AS skipped,
                   (SELECT COUNT(*) FROM ingest_issues i WHERE i.source_id=f.source_id AND i.folder_path=f.folder_path
                      AND i.kind='message' AND i.resolved_utc IS NULL) AS open_issues
            FROM source_folders f JOIN sources s ON s.id=f.source_id
            ORDER BY s.path, f.folder_path
            """));
        report.Issues.AddRange(repo.GetOpenIssues());

        var srcList = repo.GetSources();
        void Add(string code, CheckSeverity sev, string description, IReadOnlyList<IntegrityFinding> findings, long? count = null)
        {
            report.Checks.Add(new IntegrityCheck(code, sev, count ?? findings.Count, description));
            report.Findings.AddRange(findings.Take(options.MaxFindingsPerCheck));
        }

        // ---------------------------------------------------------------- sources
        if (report.LiveChecked) LiveCheck(report, srcList, ct);
        Add("source_not_done", CheckSeverity.Error, "Nguồn .pst chưa quét xong / Source not fully scanned",
            srcList.Where(s => s.Status != "done")
                .Select(s => new IntegrityFinding("source_not_done", s.Path, $"{s.Status}: {s.LastError}")).ToList());
        Add("folder_unaccounted", CheckSeverity.Error,
            "Số item trong PST ≠ email + item bỏ qua + lỗi / PST item count does not reconcile",
            report.Folders.Where(f => f.Unaccounted is { } u && u != 0)
                .Select(f => new IntegrityFinding("folder_unaccounted", $"{f.SourcePath} › {f.FolderPath}",
                    $"PST {f.ExpectedCount:N0} = email {f.Emails:N0} + skipped {f.Skipped:N0} + issues {f.OpenIssues:N0} + unaccounted {f.Unaccounted:N0}"))
                .ToList());
        Add("folder_count_unknown", CheckSeverity.Info,
            "Folder quét bằng phiên bản cũ, chưa có số item để đối chiếu (chạy kiểm tra trực tiếp với PST) / Folder count unknown",
            report.Folders.Where(f => f.ExpectedCount < 0)
                .Select(f => new IntegrityFinding("folder_count_unknown", $"{f.SourcePath} › {f.FolderPath}", f.Status)).ToList());
        Add("ingest_issue", CheckSeverity.Error, "Folder/email/.eml chưa đọc hoặc chưa ghi được / Open ingest issues",
            report.Issues.Select(i => new IntegrityFinding("ingest_issue", $"{i.SourcePath} › {i.FolderPath} › {i.SourceKey}",
                $"{i.Kind} (x{i.Attempts}): {i.Message}")).ToList());

        // ---------------------------------------------------------------- store
        progress?.Report(new PipelineProgress("verify", "Store", 0, 0));
        Add("email_without_source", CheckSeverity.Warning, "Email không còn gắn với nguồn nào / Email without any source occurrence",
            Query(c, "email_without_source", """
                SELECT e.id AS ref, e.subject AS detail FROM emails e
                WHERE NOT EXISTS (SELECT 1 FROM email_occurrences o WHERE o.email_id=e.id)
                """));
        Add("eml_missing_path", CheckSeverity.Error, "Email chưa có file .eml trong kho / Email has no .eml",
            Query(c, "eml_missing_path", "SELECT id AS ref, subject AS detail FROM emails WHERE purged=0 AND eml_path IS NULL"));
        if (options.CheckEmlFiles)
        {
            var missing = new List<IntegrityFinding>();
            long n = 0;
            foreach (var (id, path) in c.Query<(long, string)>("SELECT id, eml_path FROM emails WHERE purged=0 AND eml_path IS NOT NULL", buffered: false))
            {
                ct.ThrowIfCancellationRequested();
                if (!File.Exists(workspace.Resolve(path))) missing.Add(new("eml_file_missing", $"email {id}", path));
                if (++n % 5000 == 0) progress?.Report(new PipelineProgress("verify", ".eml", n, 0));
            }
            Add("eml_file_missing", CheckSeverity.Error, "File .eml đã ghi nhận nhưng không tồn tại / .eml file missing", missing);
        }

        // ---------------------------------------------------------------- threads / classification / AI
        progress?.Report(new PipelineProgress("verify", "Threads", 0, 0));
        Add("email_without_thread", CheckSeverity.Error, "Email chưa thuộc luồng nào (cần chạy Phân nhóm lại) / Email without thread",
            Query(c, "email_without_thread", "SELECT id AS ref, subject AS detail FROM emails WHERE purged=0 AND thread_id IS NULL"));
        Add("thread_data_orphan", CheckSeverity.Warning,
            "Dữ liệu của luồng không còn tồn tại (chạy Phân nhóm lại để dọn) / Data of a thread that no longer exists",
            Query(c, "thread_data_orphan", """
                SELECT thread_id AS ref, 'insight' AS detail FROM thread_insights WHERE thread_id NOT IN (SELECT id FROM threads)
                UNION ALL SELECT DISTINCT thread_id, 'facts' FROM thread_facts WHERE thread_id NOT IN (SELECT id FROM threads)
                UNION ALL SELECT DISTINCT thread_id, 'topics' FROM thread_topics WHERE thread_id NOT IN (SELECT id FROM threads)
                UNION ALL SELECT DISTINCT thread_id, 'service lines' FROM thread_service_lines WHERE thread_id NOT IN (SELECT id FROM threads)
                UNION ALL SELECT ref_id, 'vector' FROM embeddings WHERE kind='thread' AND ref_id NOT IN (SELECT id FROM threads)
                UNION ALL SELECT thread_id, 'legal hold ' || hold_id FROM hold_items WHERE kind='thread' AND thread_id NOT IN (SELECT id FROM threads)
                """));
        Add("thread_unclassified", CheckSeverity.Warning,
            "Luồng chưa phân nhóm — AI không phân tích các luồng này / Unclassified threads are not analysed",
            Query(c, "thread_unclassified", "SELECT id AS ref, subject AS detail FROM threads WHERE \"group\"=0"));
        Add("thread_manual_classification", CheckSeverity.Info, "Luồng được phân nhóm thủ công / Manually classified threads",
            Query(c, "thread_manual_classification", "SELECT id AS ref, COALESCE(class_override_note,'') AS detail FROM threads WHERE class_override_group IS NOT NULL"));
        Add("thread_failed", CheckSeverity.Warning, "Luồng AI phân tích lỗi / Threads whose analysis failed",
            Query(c, "thread_failed", "SELECT id AS ref, COALESCE(analysis_error,'') AS detail FROM threads WHERE analysis_status=3"));
        Add("thread_not_analysed", CheckSeverity.Info, "Luồng chưa được AI phân tích / Threads not analysed yet",
            Query(c, "thread_not_analysed", "SELECT id AS ref, subject AS detail FROM threads WHERE \"group\"<>0 AND analysis_status IN (0,1,5)"));
        Add("thread_too_large_for_mcp", CheckSeverity.Info,
            "Luồng > 150 email: chế độ MCP không nhận, cần dùng provider API / Threads too large for MCP mode",
            Query(c, "thread_too_large_for_mcp", "SELECT id AS ref, email_count || ' emails: ' || subject AS detail FROM threads WHERE \"group\"<>0 AND analysis_status IN (0,1,3,5) AND email_count > 150"));
        Add("email_not_assessed", CheckSeverity.Error,
            "Email trong luồng đã phân tích nhưng chưa có điểm / Email in an analysed thread without assessment",
            Query(c, "email_not_assessed", """
                SELECT e.id AS ref, 'thread ' || e.thread_id || ': ' || e.subject AS detail
                FROM emails e JOIN threads t ON t.id=e.thread_id
                WHERE e.purged=0 AND t.analysis_status=2 AND NOT EXISTS (SELECT 1 FROM assessments a WHERE a.email_id=e.id)
                """));
        Add("assessment_default_kept", CheckSeverity.Warning,
            "AI bỏ sót email — đang GIỮ mặc định, cần duyệt tay / Not scored by the AI, kept by default",
            Query(c, "assessment_default_kept", """
                SELECT a.email_id AS ref, 'thread ' || a.thread_id AS detail FROM assessments a JOIN emails e ON e.id=a.email_id
                WHERE e.purged=0 AND a.source='default_missing' AND a.override_disposition IS NULL
                """));
        Add("thread_truncated", CheckSeverity.Info,
            "Luồng quá dài, nội dung gửi AI đã bị cắt bớt / Thread content was truncated for the AI",
            Query(c, "thread_truncated", "SELECT id AS ref, subject AS detail FROM threads WHERE truncated=1"));
        Add("thread_old_prompt", CheckSeverity.Info,
            "Luồng được chấm bằng phiên bản rubric cũ / Analysed with an older prompt version",
            Query(c, "thread_old_prompt", $"SELECT id AS ref, COALESCE(prompt_version,'(none)') AS detail FROM threads WHERE analysis_status=2 AND COALESCE(prompt_version,'') <> '{Analysis.AnalysisPrompt.EffectiveVersion(Analysis.AnalysisRubric.Load(repo))}'"));
        Add("assessment_thread_mismatch", CheckSeverity.Warning,
            "Đánh giá gắn với luồng khác luồng hiện tại của email / Assessment points at another thread",
            Query(c, "assessment_thread_mismatch", """
                SELECT a.email_id AS ref, 'assessment thread ' || a.thread_id || ' ≠ email thread ' || COALESCE(e.thread_id,'NULL') AS detail
                FROM assessments a JOIN emails e ON e.id=a.email_id
                WHERE e.purged=0 AND (e.thread_id IS NULL OR e.thread_id<>a.thread_id)
                """));
        return report;
    }

    private static List<IntegrityFinding> Query(System.Data.IDbConnection c, string code, string sql) =>
        c.Query<(long Ref, string? Detail)>(sql).Select(r => new IntegrityFinding(code, r.Ref.ToString(), r.Detail ?? "")).ToList();

    /// <summary>Opens each source read-only and compares its folder list and item counts with what was scanned.</summary>
    private void LiveCheck(IntegrityReport report, IReadOnlyList<SourceInfo> srcList, CancellationToken ct)
    {
        var findings = new List<IntegrityFinding>();
        var unreadable = new List<IntegrityFinding>();
        foreach (var s in srcList)
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(s.Path)) { unreadable.Add(new("source_unreadable", s.Path, "file not found")); continue; }
            if (!sources!.CanOpen(s.Path)) continue;
            IReadOnlyList<SourceFolder> live;
            try
            {
                using var src = sources.Open(s.Path);
                live = src.GetFolders();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or FormatException)
            {
                unreadable.Add(new("source_unreadable", s.Path, ex.Message));
                continue;
            }
            var known = report.Folders.Where(f => f.SourceId == s.Id).ToDictionary(f => f.FolderPath, StringComparer.Ordinal);
            foreach (var g in live.GroupBy(f => f.Path, StringComparer.Ordinal))
            {
                var count = g.Sum(f => (long)f.ItemCount);
                if (known.TryGetValue(g.Key, out var f)) f.LiveItemCount = count;
                else if (count > 0) findings.Add(new("folder_not_scanned", $"{s.Path} › {g.Key}", $"{count:N0} items"));
            }
        }
        report.Checks.Add(new("source_unreadable", CheckSeverity.Warning, unreadable.Count,
            "Không mở được file nguồn để đối chiếu (Outlook đang khóa?) / Source could not be opened"));
        report.Findings.AddRange(unreadable);
        report.Checks.Add(new("folder_not_scanned", CheckSeverity.Error, findings.Count,
            "Folder có trong PST nhưng chưa được quét / Folder present in the PST but never scanned"));
        report.Findings.AddRange(findings);
    }

    // ------------------------------------------------------------------ Excel
    public static void WriteWorkbook(IntegrityReport report, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var wb = new XLWorkbook();
        var sum = Sheet(wb, "Summary", ["Check", "Severity", "Count", "Description"]);
        int r = 2;
        foreach (var ch in report.Checks)
        {
            sum.Cell(r, 1).Value = ch.Code;
            sum.Cell(r, 2).Value = ch.Severity.ToString();
            sum.Cell(r, 3).Value = ch.Count;
            sum.Cell(r, 4).Value = ch.Description;
            if (ch.Count > 0 && ch.Severity != CheckSeverity.Info)
                sum.Row(r).Style.Font.FontColor = ch.Severity == CheckSeverity.Error ? XLColor.DarkRed : XLColor.DarkOrange;
            r++;
        }
        sum.Cell(r + 1, 1).Value = "Generated (UTC)";
        sum.Cell(r + 1, 2).Value = report.CreatedUtc;
        sum.Cell(r + 2, 1).Value = "Live PST check";
        sum.Cell(r + 2, 2).Value = report.LiveChecked ? "Yes" : "No";
        sum.Cell(r + 3, 1).Value = "Result";
        sum.Cell(r + 3, 2).Value = report.IsClean ? "OK" : "ATTENTION";

        var fs = Sheet(wb, "Folders", ["Source", "Folder", "Status", "PST items (scan)", "PST items (now)", "Emails", "Skipped", "Open issues", "Unaccounted", "Last scan (UTC)"]);
        r = 2;
        foreach (var f in report.Folders)
        {
            fs.Cell(r, 1).Value = f.SourcePath;
            fs.Cell(r, 2).Value = f.FolderPath;
            fs.Cell(r, 3).Value = f.Status;
            if (f.PstItemCount >= 0) fs.Cell(r, 4).Value = f.PstItemCount;
            if (f.LiveItemCount >= 0) fs.Cell(r, 5).Value = f.LiveItemCount;
            fs.Cell(r, 6).Value = f.Emails;
            fs.Cell(r, 7).Value = f.Skipped;
            fs.Cell(r, 8).Value = f.OpenIssues;
            if (f.Unaccounted is { } u)
            {
                fs.Cell(r, 9).Value = u;
                if (u != 0) fs.Cell(r, 9).Style.Font.FontColor = XLColor.DarkRed;
            }
            if (f.LastScanUtc is { } d) fs.Cell(r, 10).Value = d;
            r++;
        }

        var ds = Sheet(wb, "Findings", ["Check", "Reference", "Detail"]);
        r = 2;
        foreach (var f in report.Findings.Take(1_000_000))
        {
            ds.Cell(r, 1).Value = f.Code;
            ds.Cell(r, 2).Value = f.Reference;
            ds.Cell(r, 3).Value = f.Detail.Length > 32_000 ? f.Detail[..32_000] : f.Detail;
            r++;
        }
        foreach (var ws in wb.Worksheets)
        {
            ws.RangeUsed()?.SetAutoFilter();
            foreach (var col in ws.ColumnsUsed()) col.Width = Math.Min(70, Math.Max(12, col.FirstCell().GetString().Length + 4));
        }
        wb.SaveAs(path);
    }

    private static IXLWorksheet Sheet(XLWorkbook wb, string name, string[] headers)
    {
        var ws = wb.Worksheets.Add(name);
        for (int i = 0; i < headers.Length; i++) ws.Cell(1, i + 1).Value = headers[i];
        var h = ws.Range(1, 1, 1, headers.Length);
        h.Style.Font.Bold = true;
        h.Style.Fill.BackgroundColor = XLColor.FromHtml("#1F4E79");
        h.Style.Font.FontColor = XLColor.White;
        ws.SheetView.FreezeRows(1);
        return ws;
    }
}
