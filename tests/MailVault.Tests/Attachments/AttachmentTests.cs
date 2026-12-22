using ClosedXML.Excel;
using Dapper;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using MailVault.Core.Agent;
using MailVault.Core.Attachments;
using MailVault.Core.Domain;
using MailVault.Core.Ingestion;
using MailVault.Core.Search;
using MailVault.Core.Setup;
using MailVault.Tests.Analysis;
using MimeKit;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace MailVault.Tests.Attachments;

public class AttachmentTests
{
    private static readonly DateTime T = new(2024, 9, 2, 2, 0, 0, DateTimeKind.Utc);

    private sealed record Env(TempWorkspace Ws, WorkspaceOperations Ops) : IDisposable
    {
        public AttachmentService Svc => new(Ws.Repo, Ws.Workspace);
        public void Dispose() => Ws.Dispose();
        public long Id(string subject)
        {
            using var c = Ws.Repo.Db.Open();
            return c.ExecuteScalar<long>("SELECT id FROM emails WHERE subject=@subject", new { subject });
        }
        public string EmlPath(long id)
        {
            using var c = Ws.Repo.Db.Open();
            return Ws.Workspace.Resolve(c.ExecuteScalar<string>("SELECT eml_path FROM emails WHERE id=@id", new { id })!);
        }
        public T1 Scalar<T1>(string sql, object? p = null)
        {
            using var c = Ws.Repo.Db.Open();
            return c.ExecuteScalar<T1>(sql, p)!;
        }
    }

    private static async Task<Env> SeedAsync()
    {
        var ws = new TempWorkspace();
        ws.Repo.SaveRules(new RuleSet
        {
            InternalDomains = [new() { Domain = "acmefirm.com" }],
            ClientDomains = [new() { Domain = "delta.vn", ClientName = "Delta" }],
        });
        var path = Path.Combine(ws.Root, "2024.pst");
        File.WriteAllText(path, "x");
        var f = new FakeMailSourceFactory();
        f.Sources[path] = new FakeMailSource(path, new()
        {
            ["Inbox"] =
            [
                Mail.Msg("1", "Hợp đồng dịch vụ và báo giá", "cfo@delta.vn", "an@acmefirm.com", T, "Gửi anh hợp đồng và báo giá.", "<a1@d>",
                    attachments: ["HopDong.pdf", "BaoGia.xlsx", "ThuMoi.docx", "logo.png", "email-cu.eml"]),
                Mail.Msg("2", "Gửi lại hợp đồng", "cfo@delta.vn", "an@acmefirm.com", T.AddDays(1), "Gửi lại bản hợp đồng.", "<a2@d>",
                    attachments: ["HopDong-copy.pdf"]),
            ],
        });
        var p = new IngestionPipeline(ws.Repo, ws.Workspace, f);
        await p.IngestAsync([path], null, null, CancellationToken.None);
        p.BuildThreads(null);
        p.Classify(null, CancellationToken.None);
        var env = new Env(ws, new WorkspaceOperations(ws.Repo, ws.Workspace));
        // The fake source writes bare .eml files; give the two emails real MIME bodies with attachments.
        var pdf = Pdf("Dieu 5. Phi dich vu: 30 trieu dong, thanh toan trong 15 ngay.");
        WriteEml(env.EmlPath(env.Id("Hợp đồng dịch vụ và báo giá")),
            ("HopDong.pdf", "application/pdf", pdf),
            ("BaoGia.xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", Xlsx()),
            ("ThuMoi.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document", Docx("Thư mời tham dự hội thảo chuyển giá.")),
            ("logo.png", "image/png", [0x89, 0x50, 0x4E, 0x47, 1, 2, 3]),
            ("email-cu.eml", "message/rfc822", Eml("Biên bản họp kick-off", "Nội dung biên bản: thống nhất phạm vi rà soát.")));
        WriteEml(env.EmlPath(env.Id("Gửi lại hợp đồng")), ("HopDong-copy.pdf", "application/pdf", pdf));
        return env;
    }

    private static byte[] Pdf(string text)
    {
        var b = new PdfDocumentBuilder();
        var page = b.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
        var font = b.AddStandard14Font(Standard14Font.Helvetica);
        page.AddText(text, 11, new UglyToad.PdfPig.Core.PdfPoint(50, 750), font);
        return b.Build();
    }

    private static byte[] Docx(string text)
    {
        using var ms = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document))
        {
            var main = doc.AddMainDocumentPart();
            main.Document = new W.Document(new W.Body(new W.Paragraph(new W.Run(new W.Text(text)))));
        }
        return ms.ToArray();
    }

    private static byte[] Xlsx()
    {
        using var wb = new XLWorkbook();
        var ws = wb.AddWorksheet("Bao gia");
        ws.Cell(1, 1).Value = "Hạng mục";
        ws.Cell(1, 2).Value = "Phí";
        ws.Cell(2, 1).Value = "Rà soát thuế nhà thầu";
        ws.Cell(2, 2).Value = 12000000;
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    private static byte[] Eml(string subject, string body)
    {
        var m = new MimeMessage { Subject = subject, Body = new TextPart("plain") { Text = body } };
        m.From.Add(new MailboxAddress("Tran Van An", "an@acmefirm.com"));
        using var ms = new MemoryStream();
        m.WriteTo(ms);
        return ms.ToArray();
    }

    private static void WriteEml(string path, params (string Name, string Type, byte[] Data)[] files)
    {
        var m = new MimeMessage { Subject = "x" };
        m.From.Add(new MailboxAddress("", "cfo@delta.vn"));
        var mixed = new Multipart("mixed") { new TextPart("plain") { Text = "Body" } };
        foreach (var (name, type, data) in files)
        {
            if (type == "message/rfc822")
            {
                mixed.Add(new MessagePart { Message = MimeMessage.Load(new MemoryStream(data)), ContentDisposition = new ContentDisposition(ContentDisposition.Attachment) { FileName = name } });
                continue;
            }
            mixed.Add(new MimePart(ContentType.Parse(type))
            {
                Content = new MimeContent(new MemoryStream(data)), ContentDisposition = new ContentDisposition(ContentDisposition.Attachment),
                ContentTransferEncoding = ContentEncoding.Base64, FileName = name,
            });
        }
        m.Body = mixed;
        using var fs = File.Create(path);
        m.WriteTo(fs);
    }

    [Fact]
    public async Task Attachments_are_read_once_per_distinct_file_and_searchable_without_accents()
    {
        using var env = await SeedAsync();
        Assert.Equal(2, env.Svc.Progress().Pending);
        Assert.Equal(SetupStepState.Pending, SetupStatus.Compute(env.Ws.Repo).Steps.Single(s => s.Id == SetupStatus.AttachmentText).State);

        var r = env.Svc.Run();
        Assert.Equal(2, r.Emails);
        Assert.Equal(6, r.Attachments);
        Assert.Equal(5, r.NewTexts);
        Assert.Equal(1, r.ReusedTexts);                                   // the same PDF sent twice is read once
        Assert.Equal(0, env.Svc.Progress().Pending);
        Assert.Equal(0, env.Svc.Run().Emails);                            // incremental: nothing left

        var list = env.Svc.ForEmail(env.Id("Hợp đồng dịch vụ và báo giá"));
        Assert.Equal(["HopDong.pdf", "BaoGia.xlsx", "ThuMoi.docx", "logo.png", "email-cu.eml"], list.Select(a => a.FileName));
        Assert.Equal(["ok", "ok", "ok", "unsupported", "ok"], list.Select(a => a.Status));

        var search = new SearchService(env.Ws.Repo);
        var pdfHits = search.SearchAttachments("phi dich vu").Items;
        Assert.Equal(2, pdfHits.Count);
        Assert.All(pdfHits, h => Assert.Contains("#A", h.Citation));
        Assert.Single(search.SearchAttachments("chuyen gia").Items);                 // .docx
        Assert.Single(search.SearchAttachments("\"thue nha thau\"").Items);           // .xlsx cell
        Assert.Single(search.SearchAttachments("bien ban kick").Items);               // attached email
        var thread = Assert.Single(search.SearchThreads("hoi thao").Items);           // only in the attachment
        Assert.Contains("ThuMoi.docx", thread.Snippet);

        var text = env.Svc.GetText(env.Id("Hợp đồng dịch vụ và báo giá"), 0);
        Assert.Contains("30 trieu", text.Text);
        Assert.Throws<ArgumentException>(() => env.Svc.GetText(env.Id("Hợp đồng dịch vụ và báo giá"), 9));
    }

    /// <summary>Emails in the seed, each with one .txt attachment holding <paramref name="text"/>(i).</summary>
    private static void AddEmails(Env env, int count, Func<int, string> text)
    {
        using var c = env.Ws.Repo.Db.Open();
        for (var i = 0; i < count; i++)
        {
            var rel = $"store/batch{i}.eml";
            Directory.CreateDirectory(Path.GetDirectoryName(env.Ws.Workspace.Resolve(rel))!);
            WriteEml(env.Ws.Workspace.Resolve(rel), ("ghi-chu.txt", "text/plain", System.Text.Encoding.UTF8.GetBytes(text(i))));
            c.Execute("""
                INSERT INTO emails(content_hash, subject, normalized_subject, to_list, cc_list, bcc_list, folder_path, body_text, body_delta, sent_utc, attachment_count, eml_path)
                VALUES('batch' || @i, 'Batch ' || @i, 'batch', '', '', '', '', '', '', '2024-01-01 00:00:00', 1, @rel)
                """, new { i, rel });
        }
    }

    [Fact]
    public async Task Batches_keep_every_email_share_texts_and_record_unreadable_ones()
    {
        using var env = await SeedAsync();
        var n = AttachmentService.BatchEmails * 2 + 3;
        AddEmails(env, n, i => "Noi dung " + i / 2);                                       // every text is used twice, also inside one batch
        File.Delete(env.EmlPath(env.Id("Batch 7")));
        var r = env.Svc.Run();
        Assert.Equal((n + 2, 0, 1), (r.Emails, r.Remaining, r.Errors));
        Assert.Equal(6 + n - 1, r.Attachments);
        Assert.Equal(5 + (n + 1) / 2, r.NewTexts);
        Assert.Equal(r.Attachments, r.NewTexts + r.ReusedTexts);
        Assert.Equal("Noi dung 13", env.Svc.GetText(env.Id("Batch 26"), 0).Text.Trim());
        Assert.NotNull(env.Scalar<string>("SELECT error FROM attachment_scans WHERE email_id=@id", new { id = env.Id("Batch 7") }));
    }

    private sealed class OnReport(Action<PipelineProgress> report) : IProgress<PipelineProgress>
    {
        public void Report(PipelineProgress value) => report(value);
    }

    [Fact]
    public async Task Cancelling_keeps_what_was_read_and_the_next_run_goes_on()
    {
        using var env = await SeedAsync();
        AddEmails(env, 60, i => "Noi dung " + i);
        using var cts = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() => env.Svc.Run(progress: new OnReport(p => { if (p.Done >= 25) cts.Cancel(); }), ct: cts.Token));
        var done = env.Svc.Progress().Scanned;
        Assert.InRange(done, 26, 61);                                                      // the full batch and the email read after it
        Assert.Equal(62 - done, env.Svc.Run().Emails);
        Assert.Equal(0, env.Svc.Progress().Pending);
    }

    [Fact]
    public async Task An_email_purged_while_its_batch_is_read_gets_no_text_and_one_sharing_its_text_is_read_again()
    {
        using var env = await SeedAsync();
        AddEmails(env, 27, i => i is 0 or 1 ? "Chung mot tep" : "Noi dung " + i);
        long a = env.Id("Batch 0"), b = env.Id("Batch 1");
        using (var c = env.Ws.Repo.Db.Open())                                             // a first, then b, then the rest
            c.Execute("UPDATE emails SET sent_utc = CASE id WHEN @a THEN '2030-01-02 00:00:00' ELSE '2030-01-01 00:00:00' END WHERE id IN (@a, @b)", new { a, b });
        // The first batch is being read when the purge happens: the reader has the text of a, and b only refers to it.
        var purged = false;
        var r = new AttachmentService(env.Ws.Repo, env.Ws.Workspace)
        {
            Reading = id => { if (id != b || purged) return; purged = true; env.Ws.Repo.MarkPurged([a]); },
        }.Run();
        Assert.True(purged);
        Assert.Equal((28, 0), (r.Emails, r.Remaining));
        Assert.Empty(env.Svc.ForEmail(a));
        Assert.Equal("Chung mot tep", env.Svc.GetText(b, 0).Text.Trim());
        Assert.Equal(0, env.Scalar<int>("SELECT COUNT(*) FROM attachment_scans WHERE email_id=@a", new { a }));
    }

    [Fact]
    public async Task Large_files_are_recorded_not_read_and_purge_drops_unshared_text()
    {
        using var env = await SeedAsync();
        env.Ws.Repo.SetSetting(WorkspaceSettings.AttachmentMaxMb, "1");
        var big = env.Id("Gửi lại hợp đồng");
        WriteEml(env.EmlPath(big), ("Scan.pdf", "application/pdf", new byte[1_200_000]));
        env.Svc.Run();
        Assert.Equal("too_large", Assert.Single(env.Svc.ForEmail(big)).Status);

        // over the limit is reported before "no extractor for this type", whose bytes are never kept
        var parts = Path.Combine(env.Ws.Root, "parts.eml");
        WriteEml(parts, ("Anh.zip", "application/zip", new byte[1_200_000]), ("Nho.zip", "application/zip", new byte[10]), ("a.txt", "text/plain", new byte[10]));
        var read = AttachmentService.ReadAttachments(parts, 1024 * 1024);
        Assert.Equal([false, false, true], read.Select(a => a.Data is not null));
        Assert.Equal(["too_large", "unsupported"], read.Take(2).Select(a => AttachmentService.Extract(a.Name, a.Size, a.Data, 1024 * 1024).Status));

        var before = env.Scalar<int>("SELECT COUNT(*) FROM attachment_texts");
        env.Ws.Repo.MarkPurged([big]);
        Assert.Empty(env.Svc.ForEmail(big));
        Assert.Equal(before - 1, env.Scalar<int>("SELECT COUNT(*) FROM attachment_texts"));    // its text was not shared
    }

    [Fact]
    public void Text_files_decode_utf8_and_fall_back_for_other_encodings()
    {
        Assert.Equal("Phí dịch vụ", AttachmentTextExtractor.Extract("a.txt", System.Text.Encoding.UTF8.GetBytes("Phí dịch vụ")).Text);
        Assert.Equal("ok", AttachmentTextExtractor.Extract("a.csv", [0x41, 0xE9, 0x42]).Status);           // not UTF-8: Latin-1
        Assert.Equal("Tiêu đề Nội dung", AttachmentTextExtractor.Extract("a.html", System.Text.Encoding.UTF8.GetBytes("<h1>Tiêu đề</h1><script>x()</script><p>Nội&nbsp;dung</p>")).Text.Replace("\n", " ").Trim());
        Assert.Equal("failed", AttachmentTextExtractor.Extract("bad.pdf", [1, 2, 3]).Status);
        Assert.Equal("unsupported", AttachmentTextExtractor.Extract("old.doc", [1, 2, 3]).Status);
    }
}
