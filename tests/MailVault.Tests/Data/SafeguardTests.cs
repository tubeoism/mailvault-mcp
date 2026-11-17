using Dapper;
using MailVault.Core.Analysis;
using MailVault.Core.Data;
using MailVault.Core.Domain;
using MailVault.Core.Export;
using MailVault.Core.Ingestion;
using MailVault.Tests.Analysis;

namespace MailVault.Tests.Data;

public class SafeguardTests
{
    private static readonly DateTime T = new(2024, 4, 2, 3, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Same_text_with_different_attachments_is_not_merged()
    {
        using var ws = new TempWorkspace();
        var path = Path.Combine(ws.Root, "a.pst");
        File.WriteAllText(path, "x");
        var f = new FakeMailSourceFactory();
        f.Sources[path] = new FakeMailSource(path, new()
        {
            ["Sent"] =
            [
                Mail.Msg("1", "Báo cáo tháng 3", "an@acmefirm.com", "ketoan@abc.com.vn", T, "Gửi chị báo cáo.", attachments: ["BaoCao_v1.xlsx"]),
                Mail.Msg("2", "Báo cáo tháng 3", "an@acmefirm.com", "ketoan@abc.com.vn", T, "Gửi chị báo cáo.", attachments: ["BaoCao_v2.xlsx"]),
                Mail.Msg("3", "Báo cáo tháng 3", "an@acmefirm.com", "ketoan@abc.com.vn", T, "Gửi chị báo cáo.", attachments: ["baocao_V2.xlsx"]),
            ],
        });
        await new IngestionPipeline(ws.Repo, ws.Workspace, f).IngestAsync([path], null, null, CancellationToken.None);
        var stats = ws.Repo.GetStats();
        Assert.Equal(2, stats.Emails);           // v1 and v2 kept apart; the third is a true duplicate of v2
        Assert.Equal(3, stats.Occurrences);
    }

    [Fact]
    public void Existing_database_is_backed_up_before_a_schema_upgrade()
    {
        using var ws = new TempWorkspace();
        using (var c = ws.Repo.Db.Open())
            c.Execute("DELETE FROM schema_version WHERE version = (SELECT MAX(version) FROM schema_version)");
        // Re-running the last migration needs its objects gone.
        using (var c = ws.Repo.Db.Open())
            c.Execute("""
                DROP TABLE audit_log; DROP INDEX ux_internal_domains; DROP INDEX ux_client_domains; DROP INDEX ux_neutral;
                DROP INDEX ux_project_rules; DROP INDEX ux_internal_topics;
                """);
        ws.Repo.Db.Migrate();
        var backups = Directory.GetFiles(Path.Combine(ws.Root, StateDatabase.BackupFolder), "mailvault_state_*.db");
        Assert.Single(backups);
    }

    [Fact]
    public void Duplicate_rules_are_stored_once()
    {
        using var ws = new TempWorkspace();
        ws.Repo.SaveRules(new RuleSet
        {
            InternalDomains = [new() { Domain = "acmefirm.com" }, new() { Domain = "ACMEFIRM.com " }],
            ClientDomains = [new() { Domain = "abc.com.vn", ClientName = "ABC" }, new() { Domain = "abc.com.vn", ClientName = "ABC 2" }],
        });
        var r = ws.Repo.LoadRules();
        Assert.Single(r.InternalDomains);
        Assert.Equal("ABC", Assert.Single(r.ClientDomains).ClientName);
        Assert.Contains(ws.Repo.GetAuditLog(), a => a.Action == "rules.save");
    }

    [Fact]
    public async Task Purge_waits_for_complete_threads_backs_up_and_is_audited()
    {
        using var ws = new TempWorkspace();
        ws.Repo.SaveRules(new RuleSet { InternalDomains = [new() { Domain = "acmefirm.com" }] });
        var path = Path.Combine(ws.Root, "a.pst");
        File.WriteAllText(path, "x");
        var f = new FakeMailSourceFactory();
        f.Sources[path] = new FakeMailSource(path, new()
        {
            ["Inbox"] =
            [
                Mail.Msg("1", "Lịch họp", "an@acmefirm.com", "binh@acmefirm.com", T, "Họp lúc 9h.", "<m1@f>"),
                Mail.Msg("2", "RE: Lịch họp", "binh@acmefirm.com", "an@acmefirm.com", T.AddHours(1), "OK.", "<m2@f>", "<m1@f>"),
            ],
        });
        var p = new IngestionPipeline(ws.Repo, ws.Workspace, f);
        await p.IngestAsync([path], null, null, CancellationToken.None);
        p.BuildThreads(null);
        p.Classify(null, CancellationToken.None);
        var threadId = ws.Repo.QueryThreads().Single().Id;
        ws.Repo.SaveAnalysis(threadId, "Họp", "[]", "fake",
            [new EmailAssessment { EmailId = 1, RetentionScore = 1, AiDisposition = Disposition.Delete, Rationale = "noise" },
             new EmailAssessment { EmailId = 2, RetentionScore = 1, AiDisposition = Disposition.Delete, Rationale = "noise" }]);
        using (var c = ws.Repo.Db.Open())
            c.Execute("UPDATE threads SET analysis_status=5 WHERE id=@threadId", new { threadId });   // e.g. a new reply arrived

        var export = new ExportService(ws.Repo, ws.Workspace);
        Assert.Equal(0, export.PurgeDeleted());                                    // thread not complete: nothing purged
        ws.Repo.SetOverride(2, Disposition.Delete);                                 // a manual DELETE is enough
        Assert.Equal(1, export.PurgeDeleted());

        Assert.NotEmpty(Directory.GetFiles(Path.Combine(ws.Root, StateDatabase.BackupFolder), "*before-purge*.db"));
        var log = ws.Repo.GetAuditLog();
        Assert.Contains(log, a => a.Action == "purge" && a.Detail.StartsWith("1 email", StringComparison.Ordinal));
        Assert.Contains(log, a => a.Action == "override" && a.EntityId == "2");
    }
}
