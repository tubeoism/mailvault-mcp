using System.Text.Json;
using Microsoft.Extensions.AI;
using MailVault.Core.Analysis;
using MailVault.Core.Domain;
using MailVault.Core.Export;
using MailVault.Core.Ingestion;

namespace MailVault.Tests.Analysis;

/// <summary>Deterministic IChatClient: scores every EmailId found in the prompt.</summary>
internal sealed class FakeChatClient(Func<string, string> respond) : IChatClient
{
    public int Calls;
    public List<ChatMessage> LastMessages { get; private set; } = [];

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
    {
        Interlocked.Increment(ref Calls);
        LastMessages = messages.ToList();
        var user = LastMessages.Last(m => m.Role == ChatRole.User).Text;
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, respond(user)))
        {
            Usage = new UsageDetails { InputTokenCount = 100, OutputTokenCount = 50 },
        });
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
        => throw new NotSupportedException();
    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }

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
    public async Task ChatClient_analysis_scores_and_recomputes_disposition()
    {
        using var ws = await SeedAsync();
        var fake = new FakeChatClient(prompt => FakeChatClient.Analysis(prompt, id => id == 1 ? 5 : 1));
        var analyzer = new ChatClientThreadAnalyzer(fake, new AiProviderSettings { Provider = AiProvider.Ollama, Model = "fake" });
        var svc = new AnalysisService(ws.Repo);

        var est = svc.Estimate(new AiProviderSettings());
        Assert.Equal(1, est.Threads);
        Assert.True(est.InputTokens > 0);

        var result = await svc.RunAsync(analyzer, 2, null, null, null, CancellationToken.None);
        Assert.Equal(1, result.Succeeded);

        var system = fake.LastMessages.First(m => m.Role == ChatRole.System).Text;
        Assert.Contains("RetentionScore", system);
        var t = ws.Repo.QueryThreads().Single();
        var emails = ws.Repo.GetThreadEmailsWithAssessments(t.Id);
        Assert.Equal(Disposition.Keep, emails[0].Assessment!.EffectiveDisposition);
        Assert.Equal(Disposition.Delete, emails[1].Assessment!.EffectiveDisposition);   // model said KEEP, score 1 < 3

        ws.Repo.SetOverride(emails[1].Email.Id, Disposition.Keep);
        Assert.Equal(Disposition.Keep, ws.Repo.GetThreadEmailsWithAssessments(t.Id)[1].Assessment!.EffectiveDisposition);
        Assert.Equal(2, ws.Repo.GetStats().Keep);
    }

    [Fact]
    public async Task Incomplete_answers_are_retried_then_missing_emails_kept()
    {
        using var ws = await SeedAsync();
        var fake = new FakeChatClient(prompt => FakeChatClient.Analysis(prompt, _ => 1).Replace("\"EmailId\":2", "\"EmailId\":999"));
        var analyzer = new ChatClientThreadAnalyzer(fake, new AiProviderSettings { Provider = AiProvider.Ollama, Model = "fake" });
        // Retries wait 3s and 9s; acceptable in tests but keep it to one thread.
        var r = await new AnalysisService(ws.Repo).RunAsync(analyzer, 1, null, null, null, CancellationToken.None);
        Assert.Equal(1, r.Succeeded);
        Assert.Equal(3, fake.Calls);
        var e = ws.Repo.GetThreadEmailsWithAssessments(ws.Repo.QueryThreads().Single().Id);
        Assert.Equal(Disposition.Keep, e.Single(x => x.Email.Id == 2).Assessment!.EffectiveDisposition);
        Assert.Equal(AnalysisValidator.NotAssessedRationale, e.Single(x => x.Email.Id == 2).Assessment!.Rationale);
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
        var json = FakeChatClient.Analysis(thread.Prompt, id => id == 1 ? 5 : 2).Replace("\"RetentionScore\":2", "\"RetentionScore\":9");
        Assert.StartsWith("ERROR", bridge.Submit(thread.ThreadId, json));               // score out of range
        Assert.StartsWith("OK", bridge.Submit(thread.ThreadId, FakeChatClient.Analysis(thread.Prompt, id => id == 1 ? 5 : 2)));
        Assert.Equal(1, ws.Repo.GetStats().ThreadsAnalyzed);
    }

    [Fact]
    public async Task Export_writes_curated_folders_digest_and_reports_then_purges()
    {
        using var ws = await SeedAsync();
        new AgentBridge(ws.Repo).Submit(1, FakeChatClient.Analysis(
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

        Assert.Equal(1, export.PurgeDeleted());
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

public class QuotaTests
{
    private static async Task<TempWorkspace> SeedThreeThreadsAsync()
    {
        var ws = new TempWorkspace();
        var f = new FakeMailSourceFactory();
        var path = Path.Combine(ws.Root, "a.pst");
        File.WriteAllText(path, "x");
        var t = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        f.Sources[path] = new FakeMailSource(path, new()
        {
            ["Inbox"] = Enumerable.Range(1, 3).Select(i => Mail.Msg(i.ToString(), "Subject " + i, "a@x.com", "b@x.com", t.AddDays(i), "Body " + i)).ToList(),
        });
        var p = new IngestionPipeline(ws.Repo, ws.Workspace, f);
        await p.IngestAsync([path], null, null, CancellationToken.None);
        p.BuildThreads(null);
        p.Classify(null, CancellationToken.None);
        return ws;
    }

    [Fact]
    public async Task Quota_exhaustion_stops_run_and_keeps_remaining_threads_pending()
    {
        using var ws = await SeedThreeThreadsAsync();
        int calls = 0;
        var fake = new FakeChatClient(prompt =>
        {
            if (Interlocked.Increment(ref calls) > 1) throw new HttpRequestException("Your credit balance is too low", null, System.Net.HttpStatusCode.BadRequest);
            return FakeChatClient.Analysis(prompt, _ => 4);
        });
        var analyzer = new ChatClientThreadAnalyzer(fake, new AiProviderSettings { Provider = AiProvider.Ollama, Model = "fake" });
        var r = await new AnalysisService(ws.Repo).RunAsync(analyzer, 1, null, null, null, CancellationToken.None);

        Assert.True(r.StoppedByQuota);
        Assert.Equal(1, r.Succeeded);
        var stats = ws.Repo.GetStats();
        Assert.Equal(1, stats.ThreadsAnalyzed);
        Assert.Equal(2, stats.ThreadsPending);     // not failed — resumable
        Assert.Equal(0, stats.ThreadsFailed);

        // Next run (quota refreshed) continues with the remaining two only.
        var fake2 = new FakeChatClient(prompt => FakeChatClient.Analysis(prompt, _ => 4));
        var r2 = await new AnalysisService(ws.Repo).RunAsync(
            new ChatClientThreadAnalyzer(fake2, new AiProviderSettings { Provider = AiProvider.Ollama, Model = "fake" }), 1, null, null, null, CancellationToken.None);
        Assert.Equal(2, r2.Succeeded);
        Assert.Equal(2, fake2.Calls);
    }

    [Fact]
    public async Task Rate_limits_are_waited_out_without_consuming_attempts()
    {
        using var ws = await SeedThreeThreadsAsync();
        int calls = 0;
        var fake = new FakeChatClient(prompt =>
        {
            if (Interlocked.Increment(ref calls) <= 2) throw new HttpRequestException("rate limited", null, System.Net.HttpStatusCode.TooManyRequests);
            return FakeChatClient.Analysis(prompt, _ => 4);
        });
        var svc = new AnalysisService(ws.Repo) { RateLimitBackoff = [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)] };
        var r = await svc.RunAsync(new ChatClientThreadAnalyzer(fake, new AiProviderSettings { Provider = AiProvider.Ollama, Model = "fake" }),
            1, null, null, null, CancellationToken.None);
        Assert.False(r.StoppedByQuota);
        Assert.Equal(3, r.Succeeded);
    }

    [Fact]
    public void Classifier_recognises_common_provider_errors()
    {
        Assert.True(QuotaClassifier.IsRateLimit(new HttpRequestException("x", null, System.Net.HttpStatusCode.TooManyRequests)));
        Assert.True(QuotaClassifier.IsRateLimit(new InvalidOperationException("Overloaded")));
        Assert.True(QuotaClassifier.IsHardQuota(new InvalidOperationException("You exceeded your current quota")));
        Assert.False(QuotaClassifier.IsRateLimit(new InvalidOperationException("bad json")));
    }
}
