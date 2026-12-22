using ClosedXML.Excel;
using MailVault.Core.Data;
using MailVault.Core.Domain;
using MailVault.Core.Export;
using MailVault.Core.Ingestion;
using MailVault.Tests.Analysis;

namespace MailVault.Tests.Export;

/// <summary>Folder + Excel export limited to branches of the classification tree.</summary>
public class ExportScopeTests
{
    private static readonly DateTime T = new(2024, 5, 6, 3, 0, 0, DateTimeKind.Utc);

    private static async Task<TempWorkspace> SeedAsync()
    {
        var ws = new TempWorkspace();
        ws.Repo.SaveRules(new RuleSet
        {
            InternalDomains = [new() { Domain = "acmefirm.com" }],
            ClientDomains = [new() { Domain = "delta.vn", ClientName = "Delta" }, new() { Domain = "abc.com.vn", ClientName = "ABC" }],
        });
        var path = Path.Combine(ws.Root, "2024.pst");
        File.WriteAllText(path, "x");
        var f = new FakeMailSourceFactory();
        f.Sources[path] = new FakeMailSource(path, new()
        {
            ["Inbox"] =
            [
                Mail.Msg("1", "Hợp đồng dịch vụ", "cfo@delta.vn", "an@acmefirm.com", T, "Dự thảo hợp đồng.", "<h1@d>"),
                Mail.Msg("2", "RE: Hợp đồng dịch vụ", "an@acmefirm.com", "cfo@delta.vn", T.AddHours(3), "Đồng ý.", "<h2@a>", "<h1@d>"),
                Mail.Msg("3", "Quyết toán thuế ABC", "ketoan@abc.com.vn", "an@acmefirm.com", T.AddDays(30), "Nhờ rà soát.", "<c1@b>"),
                Mail.Msg("4", "Lịch họp nội bộ", "an@acmefirm.com", "binh@acmefirm.com", T.AddDays(2), "Họp 9h.", "<n1@a>"),
            ],
        });
        var p = new IngestionPipeline(ws.Repo, ws.Workspace, f);
        await p.IngestAsync([path], null, null, CancellationToken.None);
        p.BuildThreads(null);
        p.Classify(null, CancellationToken.None);
        return ws;
    }

    [Fact]
    public async Task The_tree_lists_groups_then_clients_then_their_projects()
    {
        using var ws = await SeedAsync();
        var tree = ExportTree.Build(ws.Repo);
        var client = Assert.Single(tree, n => n.Group == ThreadGroup.Client);
        Assert.Equal(2, client.Threads);
        Assert.Equal(["ABC", "Delta"], client.Children.Select(c => c.Name));
        var delta = client.Children.Single(c => c.Name == "Delta");
        Assert.Equal(["Delta", ThreadRecord.GeneralFolder], Assert.Single(delta.Children).Path);
        Assert.Contains(tree, n => n.Group == ThreadGroup.Internal);
    }

    [Fact]
    public async Task Attachments_that_cannot_be_saved_are_counted_and_logged()
    {
        using var ws = await SeedAsync();
        using (var c = ws.Repo.Db.Open())
        {
            var (id, eml) = Dapper.SqlMapper.QueryFirst<(long, string)>(c, "SELECT id, eml_path FROM emails ORDER BY id LIMIT 1");
            Dapper.SqlMapper.Execute(c, "UPDATE emails SET attachment_count=2 WHERE id=@id", new { id });
            var body = new MimeKit.BodyBuilder { TextBody = "Gửi tài liệu." };
            body.Attachments.Add("a.txt", System.Text.Encoding.UTF8.GetBytes("một"));
            body.Attachments.Add("b.txt", System.Text.Encoding.UTF8.GetBytes("hai"));
            new MimeKit.MimeMessage { Subject = "Tài liệu", Body = body.ToMessageBody() }.WriteTo(ws.Workspace.Resolve(eml));
        }
        var export = new ExportService(ws.Repo, ws.Workspace);
        var root = Path.Combine(ws.Workspace.OutputRoot, "thu");
        var options = new ExportOptions(root, IncludePending: true);
        Assert.Equal(0, export.Export(options, null, CancellationToken.None).AttachmentErrors);
        var folder = Assert.Single(Directory.GetDirectories(root, "attachments", SearchOption.AllDirectories));
        Assert.Equal(["a.txt", "b.txt"], Directory.GetFiles(folder, "*.txt", SearchOption.AllDirectories).Select(Path.GetFileName).Order());

        Directory.Delete(folder, true);
        File.WriteAllText(folder, "a file where the folder should be");
        Assert.Equal(2, export.Export(options, null, CancellationToken.None).AttachmentErrors);
        Assert.Contains("attachment 2", string.Concat(Directory.GetFiles(ws.Workspace.LogsRoot, "*.log").Select(File.ReadAllText)));
    }

    [Fact]
    public async Task Only_the_chosen_branches_are_exported_in_folders_and_reports()
    {
        using var ws = await SeedAsync();
        var scope = ExportScopeItem.ParseList("client/Delta; INTERNAL");
        Assert.Equal(["CLIENT/Delta", "INTERNAL"], scope!.Select(s => s.ToString()));

        var s = new ExportService(ws.Repo, ws.Workspace)
            .Export(new ExportOptions(ws.Workspace.OutputRoot, IncludePending: true, Scope: scope), null, CancellationToken.None);
        Assert.Equal(2, s.Threads);
        Assert.True(Directory.Exists(Path.Combine(ws.Workspace.OutputRoot, "CLIENT", "Delta")));
        Assert.False(Directory.Exists(Path.Combine(ws.Workspace.OutputRoot, "CLIENT", "ABC")));
        Assert.True(Directory.Exists(Path.Combine(ws.Workspace.OutputRoot, "INTERNAL")));

        using var wb = new XLWorkbook(s.CatalogPath);
        var subjects = wb.Worksheet(1).RowsUsed().Skip(1).Select(r => r.Cells().Select(c => c.GetString()).ToList()).ToList();
        Assert.Equal(3, subjects.Count);                                       // 2 Delta + 1 internal email
        Assert.DoesNotContain(subjects, r => r.Contains("Quyết toán thuế ABC"));
    }

    [Fact]
    public void A_bad_group_in_the_scope_is_refused()
    {
        Assert.Null(ExportScopeItem.ParseList(" "));
        Assert.Throws<ArgumentException>(() => ExportScopeItem.ParseList("CLIENTS/Delta"));
    }
}
