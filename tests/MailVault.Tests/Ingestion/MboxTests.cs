using Dapper;
using MimeKit;
using MailVault.Core.Domain;
using MailVault.Core.Export;
using MailVault.Core.Ingestion;
using MailVault.Ingestion;

namespace MailVault.Tests.Ingestion;

/// <summary>.mbox in (Gmail Takeout, Thunderbird) and out (mboxrd files per client / project / topic).</summary>
public class MboxTests
{
    private static string Message(string id, string from, string to, string subject, string date, string body, string? inReplyTo = null) =>
        $"From: {from}\nTo: {to}\nSubject: {subject}\nDate: {date}\nMessage-ID: <{id}>\n"
        + (inReplyTo is null ? "" : $"In-Reply-To: <{inReplyTo}>\n")
        + $"MIME-Version: 1.0\nContent-Type: text/plain; charset=utf-8\nContent-Transfer-Encoding: 8bit\n\n{body}\n";

    private static string WriteMbox(string dir)
    {
        var path = Path.Combine(dir, "Takeout.mbox");
        var text =
            "From 1700000001@xxx Mon Jan  1 10:00:00 +0000 2024\n" +
            Message("a1@delta.vn", "CFO <cfo@delta.vn>", "an@acmefirm.com", "Hợp đồng dịch vụ", "Mon, 01 Jan 2024 10:00:00 +0000",
                "Gửi anh dự thảo.\n>From the client side, all good.") + "\n" +
            "From 1700000002@xxx Mon Jan  1 12:00:00 +0000 2024\n" +
            Message("a2@acmefirm.com", "Tran Van An <an@acmefirm.com>", "cfo@delta.vn", "RE: Hợp đồng dịch vụ", "Mon, 01 Jan 2024 12:00:00 +0000",
                "Đồng ý.", "a1@delta.vn") + "\n" +
            "From 1700000003@xxx Tue Jan  2 09:00:00 +0000 2024\n" +
            Message("n1@acmefirm.com", "an@acmefirm.com", "binh@acmefirm.com", "Lịch họp", "Tue, 02 Jan 2024 09:00:00 +0000", "Họp 9h.") + "\n";
        File.WriteAllText(path, text, new System.Text.UTF8Encoding(false));
        return path;
    }

    [Fact]
    public async Task An_mbox_file_is_read_like_a_pst_and_written_back_as_mbox_files()
    {
        using var ws = new TempWorkspace();
        ws.Repo.SaveRules(new RuleSet
        {
            InternalDomains = [new() { Domain = "acmefirm.com" }],
            ClientDomains = [new() { Domain = "delta.vn", ClientName = "Delta" }],
        });
        var src = Path.Combine(ws.Root, "src");
        Directory.CreateDirectory(src);
        var path = WriteMbox(src);
        var before = File.GetLastWriteTimeUtc(path);

        var factory = new MailSourceFactory();
        Assert.True(factory.CanOpen(path));
        using (var source = factory.Open(path))
            Assert.Equal(3, Assert.Single(source.GetFolders()).ItemCount);

        var p = new IngestionPipeline(ws.Repo, ws.Workspace, factory);
        await p.IngestAsync([path], null, null, CancellationToken.None);
        p.BuildThreads(null);
        p.Classify(null, CancellationToken.None);
        Assert.Equal(before, File.GetLastWriteTimeUtc(path));                         // read-only

        using (var c = ws.Repo.Db.Open())
        {
            Assert.Equal(3, c.ExecuteScalar<int>("SELECT COUNT(*) FROM emails"));
            Assert.Equal(2, c.ExecuteScalar<int>("SELECT COUNT(*) FROM threads"));       // the reply joins its thread
            Assert.Equal("cfo@delta.vn", c.ExecuteScalar<string>("SELECT sender_address FROM emails WHERE subject='Hợp đồng dịch vụ'"));
            Assert.Equal(1, c.ExecuteScalar<int>("SELECT COUNT(*) FROM threads WHERE client_name='Delta'"));
            // Everything KEEP, then export.
            c.Execute("INSERT INTO assessments(email_id, thread_id, retention_score, ai_disposition) SELECT id, thread_id, 5, 0 FROM emails");
        }

        // Rescanning reads nothing new (stable keys = byte offsets).
        await p.IngestAsync([path], null, null, CancellationToken.None);
        using (var c = ws.Repo.Db.Open()) Assert.Equal(3, c.ExecuteScalar<int>("SELECT COUNT(*) FROM email_occurrences"));

        var outDir = Path.Combine(ws.Root, "out_mbox");
        var r = new MboxExportService(ws.Repo, ws.Workspace).Export(new MboxExportOptions(outDir), null, CancellationToken.None);
        Assert.Equal((3, 2, 0), (r.Emails, r.Files, r.Skipped));
        var files = Directory.GetFiles(outDir, "*.mbox", SearchOption.AllDirectories);
        Assert.Equal(2, files.Length);
        var delta = files.Single(f => f.Contains("Delta"));
        using (var s = File.OpenRead(delta))
        {
            var parser = new MimeParser(s, MimeFormat.Mbox);
            var subjects = new List<string>();
            while (!parser.IsEndOfStream) subjects.Add(parser.ParseMessage().Subject ?? "");
            Assert.Equal(["Hợp đồng dịch vụ", "RE: Hợp đồng dịch vụ"], subjects);
        }
        Assert.Contains("\n>>From the client side", File.ReadAllText(delta).Replace("\r\n", "\n")); // mboxrd quoting

        // Never into a folder that already has files.
        Assert.Throws<IOException>(() => new MboxExportService(ws.Repo, ws.Workspace).Export(new MboxExportOptions(outDir), null, CancellationToken.None));
    }

    [Fact]
    public void Message_separators_are_counted_at_line_starts_only()
    {
        var text = "From a\nx From b\n>From c\nFrom d\n"u8.ToArray();
        Assert.Equal(2, MboxMailSource.CountMessages(new MemoryStream(text)));
    }
}
