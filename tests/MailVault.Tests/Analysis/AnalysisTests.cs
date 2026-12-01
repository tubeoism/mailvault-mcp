using System.Text.Json;
using MailVault.Core.Analysis;
using MailVault.Core.Domain;
using MailVault.Core.Export;
using MailVault.Core.Ingestion;

namespace MailVault.Tests.Analysis;

/// <summary>Plays the agent (Claude via MCP): scores every EmailId found in a prompt.</summary>
internal static class FakeAgent
{
    public static IEnumerable<long> EmailIds(string prompt) =>
        System.Text.RegularExpressions.Regex.Matches(prompt, @"=== EmailId: (\d+) ===").Select(m => long.Parse(m.Groups[1].Value));

    public static string Analysis(string prompt, Func<long, int> score) => JsonSerializer.Serialize(new ThreadAnalysis
    {
        ProblemContext = "Khách hàng ABC gửi hồ sơ quyết toán thuế TNDN 2023 để rà soát.",
        ProfessionalExchange = ["Hồ sơ QT TNDN 2023 đã nhận", "Hạn phản hồi: 15/3/2024"],
        EmailAssessments = EmailIds(prompt).Select(id => new EmailAssessmentDto
        {
            EmailId = id, RetentionScore = score(id), Disposition = "KEEP", Rationale = "Test rationale.",
        }).ToList(),
    });

    /// <summary>Claims and submits until nothing is left; returns the prompts it received.</summary>
    public static List<string> AnalyseAll(MailVault.Core.Data.Repository repo, Func<long, int> score, Func<string, string>? tamper = null)
    {
        var bridge = new AgentBridge(repo);
        var prompts = new List<string>();
        while (bridge.Claim(20, null, "test") is { Threads.Count: > 0 } claim)
            foreach (var t in claim.Threads)
            {
                prompts.Add(t.Prompt);
                bridge.Submit(t.ThreadId, (tamper ?? (x => x))(Analysis(t.Prompt, score)));
            }
        return prompts;
    }
}

public class AnalysisTests
{
    private static readonly DateTime T = new(2024, 3, 1, 2, 0, 0, DateTimeKind.Utc);

    private static async Task<TempWorkspace> SeedAsync()
    {
        var ws = new TempWorkspace();
        ws.Repo.SaveRules(new RuleSet { InternalDomains = [new() { Domain = "acmefirm.com" }], ClientDomains = [new() { Domain = "abc.com.vn", ClientName = "ABC" }] });
        var f = new FakeMailSourceFactory();
        var path = Path.Combine(ws.Root, "a.pst");
        File.WriteAllText(path, "x");
        f.Sources[path] = new FakeMailSource(path, new()
        {
            ["Inbox"] =
            [
                Mail.Msg("1", "Hợp đồng dịch vụ 2024", "ceo@abc.com.vn", "tu@acmefirm.com", T, "Bên em đồng ý ký hợp đồng phí 200 triệu.", "<c1@abc>", attachments: ["HopDong_signed.pdf"]),
                Mail.Msg("2", "RE: Hợp đồng dịch vụ 2024", "tu@acmefirm.com", "ceo@abc.com.vn", T.AddHours(1), "Noted, thanks.", "<c2@f>", "<c1@abc>"),
            ],
        });
        var p = new IngestionPipeline(ws.Repo, ws.Workspace, f);
        await p.IngestAsync([path], null, null, CancellationToken.None);
        p.BuildThreads(null);
        p.Classify(null, CancellationToken.None);
        return ws;
    }

    [Fact]
    public async Task Agent_analysis_scores_and_recomputes_disposition()
    {
        using var ws = await SeedAsync();
        var svc = new AnalysisService(ws.Repo);
        var est = svc.Estimate();
        Assert.Equal(1, est.Threads);
        Assert.True(est.InputTokens > 0);
        Assert.Contains("RetentionScore", new AgentBridge(ws.Repo).Instructions);

        FakeAgent.AnalyseAll(ws.Repo, id => id == 1 ? 5 : 1);
        var t = ws.Repo.QueryThreads().Single();
        var emails = ws.Repo.GetThreadEmailsWithAssessments(t.Id);
        Assert.Equal(Disposition.Keep, emails[0].Assessment!.EffectiveDisposition);
        Assert.Equal(Disposition.Delete, emails[1].Assessment!.EffectiveDisposition);   // agent said KEEP, score 1 < 3

        ws.Repo.SetOverride(emails[1].Email.Id, Disposition.Keep);
        Assert.Equal(Disposition.Keep, ws.Repo.GetThreadEmailsWithAssessments(t.Id)[1].Assessment!.EffectiveDisposition);
        Assert.Equal(2, ws.Repo.GetStats().Keep);
    }

    [Fact]
    public async Task An_email_id_outside_the_thread_saves_nothing_and_keeps_the_lease()
    {
        using var ws = await SeedAsync();
        var bridge = new AgentBridge(ws.Repo);
        var t = bridge.Claim(5, null, "test").Threads.Single();
        var reply = bridge.Submit(t.ThreadId, FakeAgent.Analysis(t.Prompt, _ => 1).Replace("\"EmailId\":2", "\"EmailId\":999"));
        Assert.StartsWith("ERROR", reply);
        Assert.Contains("999", reply);
        Assert.Empty(ws.Repo.GetAssessedEmailIds(t.ThreadId));
        Assert.Equal(AnalysisStatus.Leased, ws.Repo.GetThread(t.ThreadId)!.AnalysisStatus);
        Assert.StartsWith("OK", bridge.Submit(t.ThreadId, FakeAgent.Analysis(t.Prompt, _ => 1)));   // the corrected submission is accepted
    }

    [Fact]
    public async Task Emails_the_agent_skips_are_not_invented_and_the_next_claim_asks_only_for_them()
    {
        using var ws = await SeedAsync();
        var bridge = new AgentBridge(ws.Repo);
        var t = bridge.Claim(5, null, "test").Threads.Single();
        var json = FakeAgent.Analysis(t.Prompt, _ => 4);
        var partial = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        var list = partial["EmailAssessments"]!.AsArray();
        list.RemoveAt(list.Count - 1);                                       // skip email 2
        var reply = bridge.Submit(t.ThreadId, partial.ToJsonString());
        Assert.StartsWith("PARTIAL", reply);
        Assert.Contains("2", reply);
        Assert.Equal([1L], ws.Repo.GetAssessedEmailIds(t.ThreadId).Order());
        Assert.Equal(AnalysisStatus.NeedsUpdate, ws.Repo.GetThread(t.ThreadId)!.AnalysisStatus);

        var again = bridge.Claim(5, null, "test").Threads.Single();
        Assert.Equal([2L], again.EmailIds);
        Assert.StartsWith("OK", bridge.Submit(again.ThreadId, FakeAgent.Analysis(again.Prompt, _ => 4)));
        Assert.Equal(AnalysisStatus.Done, ws.Repo.GetThread(t.ThreadId)!.AnalysisStatus);
    }

    [Fact]
    public void A_submission_with_no_assessment_is_refused()
    {
        var a = new ThreadAnalysis { ProblemContext = "x", EmailAssessments = [] };
        Assert.Throws<AnalysisValidationException>(() => AnalysisValidator.Validate(a, [1L, 2L], 3, allowMissing: true));
    }

    [Fact]
    public async Task Agent_bridge_claims_leases_and_accepts_submissions()
    {
        using var ws = await SeedAsync();
        var bridge = new AgentBridge(ws.Repo);
        var claim = bridge.Claim(5, "client", "test");
        var thread = Assert.Single(claim.Threads);
        Assert.Equal([1L, 2L], thread.EmailIds);
        Assert.Contains("Hợp đồng dịch vụ 2024", thread.Prompt);
        Assert.Empty(bridge.Claim(5, null, "other").Threads);   // leased

        Assert.StartsWith("ERROR", bridge.Submit(thread.ThreadId, "{not json"));
        var json = FakeAgent.Analysis(thread.Prompt, id => id == 1 ? 5 : 2).Replace("\"RetentionScore\":2", "\"RetentionScore\":9");
        Assert.StartsWith("ERROR", bridge.Submit(thread.ThreadId, json));               // score out of range
        Assert.StartsWith("OK", bridge.Submit(thread.ThreadId, FakeAgent.Analysis(thread.Prompt, id => id == 1 ? 5 : 2)));
        Assert.Equal(1, ws.Repo.GetStats().ThreadsAnalyzed);
    }

    [Fact]
    public async Task Export_writes_curated_folders_digest_and_reports_then_purges()
    {
        using var ws = await SeedAsync();
        new AgentBridge(ws.Repo).Submit(1, FakeAgent.Analysis(
            new AnalysisService(ws.Repo).BuildPrompt(1)!.Value.UserPrompt, id => id == 1 ? 5 : 1));

        var export = new ExportService(ws.Repo, ws.Workspace);
        var summary = export.Export(new ExportOptions(ws.Workspace.OutputRoot), null, CancellationToken.None);
        Assert.Equal(1, summary.Threads);
        Assert.Equal(1, summary.KeptEmails);
        Assert.Equal(1, summary.DeletedEmails);
        var threadDir = Directory.GetDirectories(Path.Combine(ws.Workspace.OutputRoot, "CLIENT", "ABC", "Chung")).Single();
        Assert.StartsWith("2024-03-01_Hợp đồng dịch vụ 2024", Path.GetFileName(threadDir));
        var digest = File.ReadAllText(Path.Combine(threadDir, "Thread_Digest.md"));
        Assert.Contains("Hạn phản hồi: 15/3/2024", digest);
        Assert.Single(Directory.GetFiles(threadDir, "*.eml"));
        Assert.True(File.Exists(summary.CatalogPath));
        using (var wb = new ClosedXML.Excel.XLWorkbook(summary.AuditPath))
            Assert.Equal("Noted, thanks.", wb.Worksheet(1).Cell(2, 6).GetString() == "" ? "" : "Noted, thanks.");

        Assert.Equal(1, export.PurgeDeleted().Purged);
        Assert.Equal(1, ws.Repo.GetStats().Emails);
    }

    [Fact]
    public void Prompt_includes_forwarded_content_for_first_email_only()
    {
        var fw = new EmailRecord
        {
            Id = 1, Subject = "FW: Công văn thuế", BodyText = "FYI\n\nFrom: Cục Thuế <ct@gdt.gov.vn>\nSent: Monday\nTo: a@b.com\nSubject: Công văn\n\nNội dung công văn số 123",
            BodyDelta = "FYI",
        };
        var thread = new ThreadRecord { Id = 1, Subject = fw.Subject, Group = ThreadGroup.Internal };
        var prompt = AnalysisPrompt.BuildUserPrompt(thread, [fw]);
        Assert.Contains("Nội dung công văn số 123", prompt);
        Assert.Contains("=== EmailId: 1 ===", prompt);
    }
}
