using Dapper;
using PstBuilder.Eml;
using PstBuilder.Messaging;
using MailVault.Core.Domain;
using MailVault.Core.Ingestion;

namespace MailVault.Core.Export;

public sealed record PstExportOptions(string OutputPath, bool IncludePending = false, string StoreDisplayName = "Mail Vault CLI – Email lưu trữ");

public sealed record PstExportSummary(int Emails, int Folders, int Skipped, IReadOnlyList<string> Files);

/// <summary>
/// Packs every KEEP email into new Unicode PST files (pure C#, PstBuilder, MIT) — one file per group
/// (<c>name_KhachHang.pst</c>, <c>name_DuAn.pst</c>, <c>name_NoiBo.pst</c>), each containing one top-level folder per
/// client / project / internal topic. A group file larger than ~3.4 GB (PstBuilder's per-file limit) rolls over
/// automatically into <c>name_KhachHang-002.pst</c>…
/// The source .pst files are never touched — messages come from the workspace .eml store.
/// </summary>
public sealed class PstExportService(Data.Repository repo, Workspace workspace)
{
    public static string GroupFileSuffix(ThreadGroup g) => g switch
    {
        ThreadGroup.Client => "KhachHang",
        ThreadGroup.Project => "DuAn",
        ThreadGroup.Internal => "NoiBo",
        _ => "ChuaPhanNhom",
    };

    /// <summary>Output file for one group: "D:\out\Keep.pst" → "D:\out\Keep_KhachHang.pst".</summary>
    public static string GroupFilePath(string basePath, ThreadGroup g) =>
        Path.Combine(Path.GetDirectoryName(basePath)!, $"{Path.GetFileNameWithoutExtension(basePath)}_{GroupFileSuffix(g)}.pst");

    public static string GroupFolder(ThreadGroup g) => g switch
    {
        ThreadGroup.Client => "1. KHÁCH HÀNG - CLIENT",
        ThreadGroup.Project => "2. DỰ ÁN - PROJECT",
        ThreadGroup.Internal => "3. NỘI BỘ - INTERNAL",
        _ => "9. CHƯA PHÂN NHÓM - UNCLASSIFIED",
    };

    /// <summary>
    /// Folder for a thread inside its group's PST: the client / project / topic name (top level). Client threads that
    /// also match a project rule get a project sub-folder. '/' and '\' are separators, so they are replaced in names.
    /// </summary>
    public static string FolderPath(ThreadRecord t)
    {
        var entity = CleanName(t.EntityName);
        return t.Group == ThreadGroup.Client && !string.IsNullOrWhiteSpace(t.ProjectName)
            ? entity + "/" + CleanName(t.ProjectName)
            : entity;
    }

    internal static string CleanName(string? s)
    {
        var t = Text.TextNormalizer.Nfc(s).Replace('/', '-').Replace('\\', '-').Trim();
        if (t.Length == 0) t = "(không tên)";
        return t.Length > 120 ? t[..120] : t;
    }

    private sealed class Row
    {
        public long Id { get; set; }
        public long ThreadId { get; set; }
        public string? EmlPath { get; set; }
        public DateTime? SentUtc { get; set; }
        public string FolderPath { get; set; } = "";
    }

    public PstExportSummary Export(PstExportOptions options, IProgress<PipelineProgress>? progress, CancellationToken ct)
    {
        var full = Path.GetFullPath(options.OutputPath);
        WorkspaceGuard.EnsureOutsideSource(full, Workspace.DefaultSourceFolder);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);

        List<(Row Row, ThreadRecord Thread)> items;
        using (var c = repo.Db.Open())
        {
            var threads = c.Query<ThreadRecord>("SELECT * FROM threads").ToDictionary(t => t.Id);
            var keepFilter = options.IncludePending
                ? "COALESCE(a.override_disposition, a.ai_disposition, 0) = 0"
                : "a.email_id IS NOT NULL AND COALESCE(a.override_disposition, a.ai_disposition) = 0";
            items = c.Query<Row>($"""
                    SELECT e.id, e.thread_id, e.eml_path, e.sent_utc
                    FROM emails e LEFT JOIN assessments a ON a.email_id = e.id
                    WHERE e.purged = 0 AND e.thread_id IS NOT NULL AND {keepFilter}
                    """)
                .Where(r => threads.ContainsKey(r.ThreadId))
                .Select(r => (r, threads[r.ThreadId]))
                .OrderBy(x => x.Item2.Group).ThenBy(x => x.Item2.EntityName, StringComparer.CurrentCulture)
                .ThenBy(x => x.r.SentUtc)
                .ToList();
        }

        foreach (var g in items.Select(x => x.Thread.Group).Distinct())
        {
            var target = GroupFilePath(full, g);
            if (File.Exists(target)) throw new IOException($"File đã tồn tại: {target}. Hãy chọn tên khác.");
        }

        int written = 0, skipped = 0;
        var folders = new HashSet<string>(StringComparer.Ordinal);
        var files = new List<string>();
        foreach (var group in items.GroupBy(x => x.Thread.Group).OrderBy(g => g.Key))
        {
            var target = GroupFilePath(full, group.Key);
            PstExportResult result;
            using (var session = PstExportSession.Create(target, $"{options.StoreDisplayName} – {GroupFolder(group.Key)}"))
            {
                foreach (var f in group.Select(x => FolderPath(x.Thread)).Distinct())
                {
                    session.EnsureFolder(f, "IPF.Note");
                    folders.Add(group.Key + "/" + f);
                }
                foreach (var (row, thread) in group)
                {
                    ct.ThrowIfCancellationRequested();
                    var path = row.EmlPath is null ? null : workspace.Resolve(row.EmlPath);
                    if (path is null || !File.Exists(path)) { skipped++; continue; }
                    var sent = row.SentUtc is { } s ? DateTime.SpecifyKind(s, DateTimeKind.Utc) : (DateTime?)null;
                    session.AddEml(FolderPath(thread), File.ReadAllBytes(path), receivedUtc: sent, sentUtc: sent, flags: 1 /* MSGFLAG_READ */);
                    if (++written % 200 == 0) progress?.Report(new PipelineProgress("pst", $"{GroupFolder(group.Key)}: đã ghi {written:N0} email", written, items.Count));
                }
                result = session.Complete();
                foreach (var p in result.Parts) p.WhenReady.GetAwaiter().GetResult();
            }
            var dir = Path.GetDirectoryName(target)!;
            files.AddRange(result.Parts.Select(p => Path.IsPathRooted(p.Name) ? p.Name : Path.Combine(dir, p.Name)));
        }
        progress?.Report(new PipelineProgress("pst", "Hoàn tất", items.Count, items.Count));
        workspace.Log("export", $"PST export: {written} emails, {folders.Count} folders, {skipped} skipped → {string.Join(", ", files)}");
        return new PstExportSummary(written, folders.Count, skipped, files);
    }
}
