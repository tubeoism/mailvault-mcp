using MailVault.Core;
using MailVault.Core.Analysis;
using MailVault.Core.Data;
using MailVault.Core.Domain;
using MailVault.Core.Ingestion;
using MailVault.Core.Knowledge;
using MailVault.Tests.Analysis;

namespace MailVault.Tests.Desktop;

/// <summary>
/// Not a test: fills the folder in MAILVAULT_UI_SAMPLE with a small fake archive (made-up names only) — scored
/// conversations, an insight and a retention rule — to look at the desktop pages by hand. Does nothing otherwise.
/// </summary>
public sealed class UiSampleWorkspace
{
    private static readonly DateTime T = new(2024, 6, 3, 2, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Build_sample_workspace_when_requested()
    {
        var folder = Environment.GetEnvironmentVariable("MAILVAULT_UI_SAMPLE");
        if (string.IsNullOrWhiteSpace(folder)) return;
        var ws = new Workspace(folder);
        ws.EnsureCreated();
        var db = new StateDatabase(ws.DatabasePath);
        db.Migrate();
        var repo = new Repository(db);
        repo.SaveRules(new RuleSet
        {
            InternalDomains = [new() { Domain = "acmefirm.com" }],
            ClientDomains = [new() { Domain = "abc.com.vn", ClientName = "ABC" }],
        });
        var f = new FakeMailSourceFactory();
        var path = Path.Combine(folder, "sample.pst");
        File.WriteAllText(path, "x");
        f.Sources[path] = new FakeMailSource(path, new()
        {
            ["Inbox"] =
            [
                Mail.Msg("1", "Hoàn thuế GTGT dự án nhà máy", "ketoan@abc.com.vn", "an@acmefirm.com", T, "Nhờ anh tư vấn hồ sơ hoàn thuế.", "<v1@abc>"),
                Mail.Msg("2", "RE: Hoàn thuế GTGT dự án nhà máy", "an@acmefirm.com", "ketoan@abc.com.vn", T.AddDays(1), "Theo Thông tư 80, phí 30 triệu.", "<v2@a>", "<v1@abc>", attachments: ["BaoGia.pdf"]),
                Mail.Msg("3", "RE: Hoàn thuế GTGT dự án nhà máy", "ketoan@abc.com.vn", "an@acmefirm.com", T.AddDays(2), "Cảm ơn anh.", "<v3@abc>", "<v2@a>"),
                Mail.Msg("4", "Bản tin thuế tháng 6", "news@delta.vn", "an@acmefirm.com", T.AddDays(3), "Tin tức.", "<n1@delta>"),
                Mail.Msg("5", "Lịch họp nội bộ", "an@acmefirm.com", "binh@acmefirm.com", T.AddDays(4), "Họp 9h thứ Hai.", "<m1@a>"),
            ],
        });
        var p = new IngestionPipeline(repo, ws, f);
        await p.IngestAsync([path], null, null, CancellationToken.None);
        p.BuildThreads(null);
        p.Classify(null, CancellationToken.None);
        FakeAgent.AnalyseAll(repo, id => id switch { 2 => 5, 1 => 4, _ => 1 });
        RetentionRules.Add(repo, Disposition.Keep, "attachment", "pdf", "Báo giá, hợp đồng");

        var vat = repo.QueryThreads().Single(t => t.Subject.Contains("GTGT"));
        var ids = repo.GetThreadEmailsWithAssessments(vat.Id).Select(e => e.Email.Id).ToList();
        new InsightService(repo).Submit(vat.Id, new ThreadInsight
        {
            Issue = "Khách hàng cần hoàn thuế GTGT cho dự án nhà máy.",
            Approach = "Tư vấn điều kiện hoàn thuế theo Thông tư 80/2021/TT-BTC, gửi báo giá.",
            Outcome = "Khách hàng đồng ý phí.",
            Topics = ["hoàn thuế GTGT", "dự án đầu tư"],
            Facts =
            [
                new() { Kind = "legal_ref", Text = "Thông tư 80/2021/TT-BTC", EmailId = ids[1], Date = "2024-06-04" },
                new() { Kind = "fee", Text = "Phí tư vấn 30 triệu đồng", EmailId = ids[1], Actor = "Acme Firm" },
            ],
        }, "claude-code");
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }
}
