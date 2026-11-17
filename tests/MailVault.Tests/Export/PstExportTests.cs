using MimeKit;
using MailVault.Core.Analysis;
using MailVault.Core.Domain;
using MailVault.Core.Export;
using MailVault.Core.Ingestion;
using MailVault.Ingestion;

namespace MailVault.Tests.Export;

public class PstExportTests
{
    private static readonly DateTime T = new(2016, 5, 1, 2, 0, 0, DateTimeKind.Utc);

    /// <summary>Fake source whose .eml writer produces real MIME (with an attachment) so the PST round-trip is meaningful.</summary>
    private static FakeMailSource Source(string path, List<SourceMessage> msgs)
    {
        var src = new FakeMailSource(path, new() { ["Inbox"] = msgs });
        return src;
    }

    [Fact]
    public async Task Keep_emails_are_packed_into_group_and_entity_folders_and_read_back()
    {
        using var ws = new TempWorkspace();
        ws.Repo.SaveRules(new RuleSet
        {
            InternalDomains = [new() { Domain = "acmefirm.com" }],
            ClientDomains = [new() { Domain = "delta.vn", ClientName = "DELTA" }],
            Projects = [new() { ProjectName = "Chuyển giá", Pattern = "chuyển giá" }],
        });
        var f = new FakeMailSourceFactory();
        var path = Path.Combine(ws.Root, "a.pst");
        File.WriteAllText(path, "x");
        f.Sources[path] = Source(path,
        [
            Mail.Msg("1", "DELTA: Báo cáo tháng 7", "ketoan@delta.vn", "tu@acmefirm.com", T, "Gửi anh báo cáo tài chính tháng 7.", "<m1@x>"),
            Mail.Msg("2", "RE: DELTA: Báo cáo tháng 7", "tu@acmefirm.com", "ketoan@delta.vn", T.AddHours(2), "OK", "<m2@x>", "<m1@x>"),
            Mail.Msg("3", "Hồ sơ chuyển giá 2016", "a@acmefirm.com", "b@acmefirm.com", T, "Dự thảo hồ sơ chuyển giá.", "<m3@x>"),
        ]);
        var p = new IngestionPipeline(ws.Repo, ws.Workspace, f);
        await p.IngestAsync([path], null, null, CancellationToken.None);
        p.BuildThreads(null);
        p.Classify(null, CancellationToken.None);

        // Replace the fake .eml payloads with real MIME including an attachment.
        foreach (var t in ws.Repo.QueryThreads())
            foreach (var e in ws.Repo.GetThreadEmailsWithAssessments(t.Id))
            {
                var msg = new MimeMessage();
                msg.From.Add(new MailboxAddress(e.Email.SenderName ?? "", e.Email.SenderAddress!));
                msg.To.Add(new MailboxAddress("", "tu@acmefirm.com"));
                msg.Subject = e.Email.Subject;
                msg.Date = new DateTimeOffset(e.Email.SentUtc!.Value);
                var b = new BodyBuilder { TextBody = e.Email.BodyText };
                b.Attachments.Add("Báo cáo.xlsx", [1, 2, 3, 4]);
                msg.Body = b.ToMessageBody();
                using var fs = File.Create(ws.Workspace.Resolve(e.Email.EmlPath!));
                msg.WriteTo(fs);
            }

        // AI: keep 1 and 3, delete the "OK" reply.
        var bridge = new AgentBridge(ws.Repo);
        foreach (var t in ws.Repo.QueryThreads())
        {
            var prompt = new AnalysisService(ws.Repo).BuildPrompt(t.Id)!.Value.UserPrompt;
            bridge.Submit(t.Id, Analysis.FakeChatClient.Analysis(prompt, id => id == 2 ? 1 : 5));
        }

        var outPath = Path.Combine(ws.Root, "out", "keep.pst");
        var r = new PstExportService(ws.Repo, ws.Workspace).Export(new PstExportOptions(outPath), null, CancellationToken.None);
        Assert.Equal(2, r.Emails);
        Assert.Equal(2, r.Folders);
        Assert.Equal([Path.Combine(ws.Root, "out", "keep_KhachHang.pst"), Path.Combine(ws.Root, "out", "keep_DuAn.pst")], r.Files);
        Assert.All(r.Files, f => Assert.True(File.Exists(f)));

        // Read back with the independent XstReader-based reader.
        using var reader = new PstMailSource(r.Files[0]);
        var client = reader.GetFolders().Single(x => x.Path.EndsWith(@"\DELTA\Chung", StringComparison.Ordinal));
        using var projectReader = new PstMailSource(r.Files[1]);
        var project = projectReader.GetFolders().Single(x => x.Path.EndsWith(@"\Chuyển giá", StringComparison.Ordinal));
        var m = reader.ReadFolder(client, new HashSet<string>(), CancellationToken.None).Single().Envelope!.Message;
        Assert.Equal("DELTA: Báo cáo tháng 7", m.Subject);
        Assert.Equal("ketoan@delta.vn", m.SenderAddress);
        Assert.Contains("báo cáo tài chính tháng 7", m.BodyText);
        Assert.Equal(["Báo cáo.xlsx"], m.AttachmentNames);
        Assert.Equal(T, m.SentDate!.Value.UtcDateTime);
        Assert.Single(projectReader.ReadFolder(project, new HashSet<string>(), CancellationToken.None));

        Assert.Throws<IOException>(() =>
            new PstExportService(ws.Repo, ws.Workspace).Export(new PstExportOptions(outPath), null, CancellationToken.None));
    }

    [Fact]
    public void Folder_names_cannot_contain_separators()
    {
        var t = new ThreadRecord { Group = ThreadGroup.Client, ClientName = "A/B\\C" };
        Assert.Equal("A-B-C/Chung", PstExportService.FolderPath(t));
        Assert.Equal("A-B-C/Thuế", PstExportService.FolderPath(new ThreadRecord { Group = ThreadGroup.Client, ClientName = "A/B\\C", ProjectName = "Thuế" }));
        Assert.Equal(Path.Combine("D:\\out", "Keep_NoiBo.pst"), PstExportService.GroupFilePath(Path.Combine("D:\\out", "Keep.pst"), ThreadGroup.Internal));
    }
}
