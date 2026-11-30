using System.Globalization;
using System.Text;
using Dapper;
using MailVault.Core.Domain;
using MailVault.Core.Ingestion;

namespace MailVault.Core.Export;

public sealed record MboxExportOptions(string OutputFolder, bool IncludePending = false);

public sealed record MboxExportSummary(int Emails, int Files, int Skipped, string Folder);

/// <summary>
/// Writes the KEEP emails as standard mbox files (mboxrd: body lines starting with "From " are quoted as "&gt;From ") that
/// Thunderbird, Apple Mail and most mail tools import: one folder per group, one .mbox file per client / project / topic
/// (same layout as the PST export). Messages come byte for byte from the workspace .eml store; sources are never touched.
/// </summary>
public sealed class MboxExportService(Data.Repository repo, Workspace workspace)
{
    private sealed class Row
    {
        public long Id { get; set; }
        public long ThreadId { get; set; }
        public string? EmlPath { get; set; }
        public DateTime? SentUtc { get; set; }
        public string? SenderAddress { get; set; }
    }

    public MboxExportSummary Export(MboxExportOptions options, IProgress<PipelineProgress>? progress, CancellationToken ct)
    {
        var root = Path.GetFullPath(options.OutputFolder);
        WorkspaceGuard.EnsureOutsideSources(root, Sources.SourceList.ProtectedRoots(repo));
        if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
            throw new IOException($"Thư mục đã có dữ liệu: {root}. Hãy chọn một thư mục trống.");
        Directory.CreateDirectory(root);

        List<(Row Row, ThreadRecord Thread)> items;
        using (var c = repo.Db.Open())
        {
            var threads = c.Query<ThreadRecord>("SELECT * FROM threads").ToDictionary(t => t.Id);
            var keepFilter = options.IncludePending
                ? "COALESCE(a.override_disposition, a.rule_disposition, a.ai_disposition, 0) = 0"
                : "a.email_id IS NOT NULL AND COALESCE(a.override_disposition, a.rule_disposition, a.ai_disposition) = 0";
            items = c.Query<Row>($"""
                    SELECT e.id, e.thread_id, e.eml_path, e.sent_utc, e.sender_address
                    FROM emails e LEFT JOIN assessments a ON a.email_id = e.id
                    WHERE e.purged = 0 AND e.thread_id IS NOT NULL AND {keepFilter}
                    """)
                .Where(r => threads.ContainsKey(r.ThreadId))
                .Select(r => (r, threads[r.ThreadId]))
                .OrderBy(x => x.Item2.Group).ThenBy(x => x.Item2.EntityName, StringComparer.CurrentCulture).ThenBy(x => x.r.SentUtc)
                .ToList();
        }

        int written = 0, skipped = 0;
        var files = 0;
        foreach (var box in items.GroupBy(x => FilePath(root, x.Thread)))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(box.Key)!);
            using var output = new FileStream(box.Key, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);
            files++;
            foreach (var (row, _) in box)
            {
                ct.ThrowIfCancellationRequested();
                var path = row.EmlPath is null ? null : workspace.Resolve(row.EmlPath);
                if (path is null || !File.Exists(path)) { skipped++; continue; }
                WriteMessage(output, File.ReadAllBytes(path), row.SenderAddress, row.SentUtc);
                if (++written % 200 == 0) progress?.Report(new PipelineProgress("mbox", $"đã ghi {written:N0} email", written, items.Count));
            }
        }
        progress?.Report(new PipelineProgress("mbox", "Hoàn tất", items.Count, items.Count));
        workspace.Log("export", $"mbox export: {written} emails, {files} files, {skipped} skipped → {root}");
        return new MboxExportSummary(written, files, skipped, root);
    }

    /// <summary>root\&lt;group folder&gt;\&lt;client&gt;\&lt;project&gt;.mbox (the last level of the PST folder path becomes the file).</summary>
    internal static string FilePath(string root, ThreadRecord t)
    {
        var parts = t.EntityFolders.Select(p => SafeFileName(PstExportService.CleanName(p))).ToList();
        if (parts.Count == 0) parts.Add("Chung");
        var dir = Path.Combine([root, SafeFileName(PstExportService.GroupFolder(t.Group)), .. parts[..^1]]);
        return Path.Combine(dir, parts[^1] + ".mbox");
    }

    private static string SafeFileName(string s)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var t = new string(s.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim().TrimEnd('.');
        return t.Length == 0 ? "_" : t;
    }

    /// <summary>One mboxrd entry: "From sender date" line, the message with "&gt;*From " lines quoted, then an empty line.</summary>
    public static void WriteMessage(Stream output, byte[] eml, string? sender, DateTime? sentUtc)
    {
        var date = (sentUtc is { } d ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : DateTime.UnixEpoch)
            .ToString("ddd MMM d HH:mm:ss yyyy", CultureInfo.InvariantCulture);
        var from = string.IsNullOrWhiteSpace(sender) || sender.Any(char.IsWhiteSpace) ? "MAILER-DAEMON" : sender;
        var header = Encoding.ASCII.GetBytes($"From {from} {date}\n");
        output.Write(header);
        var start = 0;
        while (start < eml.Length)
        {
            var nl = Array.IndexOf(eml, (byte)'\n', start);
            var end = nl < 0 ? eml.Length : nl + 1;
            if (IsFromLine(eml, start, end)) output.WriteByte((byte)'>');
            output.Write(eml, start, end - start);
            start = end;
        }
        if (eml.Length > 0 && eml[^1] != (byte)'\n') output.WriteByte((byte)'\n');
        output.WriteByte((byte)'\n');
    }

    /// <summary>The line matches ^&gt;*From  (so reading it back strips exactly one '&gt;').</summary>
    private static bool IsFromLine(byte[] b, int start, int end)
    {
        var i = start;
        while (i < end && b[i] == (byte)'>') i++;
        ReadOnlySpan<byte> from = "From "u8;
        return end - i >= from.Length && b.AsSpan(i, from.Length).SequenceEqual(from);
    }
}
