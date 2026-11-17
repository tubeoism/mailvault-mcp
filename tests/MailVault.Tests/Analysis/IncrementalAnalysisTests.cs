using MailVault.Core.Analysis;
using MailVault.Core.Domain;
using MailVault.Core.Export;
using MailVault.Core.Ingestion;

namespace MailVault.Tests.Analysis;

/// <summary>New emails in an analysed thread cost tokens only for themselves; nothing already scored is redone or lost.</summary>
public class IncrementalAnalysisTests
{
    private static readonly DateTime T = new(2024, 3, 1, 2, 0, 0, DateTimeKind.Utc);

    private sealed record Env(TempWorkspace Ws, IngestionPipeline Pipeline, FakeMailSource Src, string Path) : IDisposable
    {
        public void Dispose() => Ws.Dispose();

        public async Task ScanAsync()
        {
            File.WriteAllText(Path, Guid.NewGuid().ToString());
            File.SetLastWriteTimeUtc(Path, DateTime.UtcNow.AddMinutes(Src.ReadCount + 1));
            await Pipeline.IngestAsync([Path], null, null, CancellationToken.None);
            Pipeline.BuildThreads(null);
            Pipeline.Classify(null, CancellationToken.None);
        }
    }

    private static async Task<Env> SeedAsync()
    {
        var ws = new TempWorkspace();
        ws.Repo.SaveRules(new RuleSet { InternalDomains = [new() { Domain = "acmefirm.com" }], ClientDomains = [new() { Domain = "abc.com.vn", ClientName = "ABC" }] });
        var f = new FakeMailSourceFactory();
        var path = Path.Combine(ws.Root, "a.pst");
        var src = new FakeMailSource(path, new()
        {
            ["Inbox"] =
            [
                Mail.Msg("1", "Hợp đồng dịch vụ 2024", "ceo@abc.com.vn", "an@acmefirm.com", T, "Bên em đồng ý ký hợp đồng phí 200 triệu.", "<c1@abc>"),
                Mail.Msg("2", "RE: Hợp đồng dịch vụ 2024", "an@acmefirm.com", "ceo@abc.com.vn", T.AddHours(1), "Noted, thanks.", "<c2@f>", "<c1@abc>"),
            ],
        });
        f.Sources[path] = src;
        var env = new Env(ws, new IngestionPipeline(ws.Repo, ws.Workspace, f), src, path);
        await env.ScanAsync();
        return env;
    }

    private static async Task<(AnalysisRunResult Result, FakeChatClient Client)> AnalyseAsync(TempWorkspace ws, Func<long, int>? score = null)
    {
        var client = new FakeChatClient(p => FakeChatClient.Analysis(p, score ?? (id => id == 1 ? 5 : 2)));
        var settings = new AiProviderSettings { Provider = AiProvider.OpenAICompatible, Model = "fake" };
        var r = await new AnalysisService(ws.Repo).RunAsync(new ChatClientThreadAnalyzer(client, settings), 1, null, null, null, CancellationToken.None);
        return (r, client);
    }

    [Fact]
    public async Task A_new_reply_is_analysed_alone_and_earlier_scores_are_kept()
    {
        using var env = await SeedAsync();
        var ws = env.Ws;
        await AnalyseAsync(ws);
        var thread = ws.Repo.QueryThreads().Single();
        ws.Repo.SetOverride(2, Disposition.Keep);                                   // a manual decision must survive

        env.Src.Folders["Inbox"].Add(Mail.Msg("3", "RE: Hợp đồng dịch vụ 2024", "ceo@abc.com.vn", "an@acmefirm.com", T.AddDays(2),
            "Bên em gửi bản hợp đồng đã ký, phụ lục phí đính kèm.", "<c3@abc>", "<c2@f>"));
        await env.ScanAsync();

        var updated = ws.Repo.QueryThreads().Single();
        Assert.Equal(thread.Id, updated.Id);                                         // same thread id
        Assert.Equal(AnalysisStatus.NeedsUpdate, updated.AnalysisStatus);
        Assert.Equal(1, ws.Repo.GetPendingVolume().Emails);                          // estimate counts only the new email

        var (result, client) = await AnalyseAsync(ws, _ => 4);
        Assert.Equal(1, result.Succeeded);
        var prompt = client.LastMessages.Last().Text;
        Assert.Contains("INCREMENTAL UPDATE", prompt);
        Assert.Contains("Previous ProblemContext", prompt);
        Assert.Equal([3L], FakeChatClient.EmailIds(prompt));                         // only the new email is assessed

        var emails = ws.Repo.GetThreadEmailsWithAssessments(thread.Id);
        Assert.Equal(5, emails.Single(e => e.Email.Id == 1).Assessment!.RetentionScore);   // untouched
        Assert.Equal(Disposition.Keep, emails.Single(e => e.Email.Id == 2).Assessment!.OverrideDisposition);
        Assert.Equal(4, emails.Single(e => e.Email.Id == 3).Assessment!.RetentionScore);
        var t = ws.Repo.GetThread(thread.Id)!;
        Assert.Equal(AnalysisStatus.Done, t.AnalysisStatus);
        Assert.Equal(3, t.AnalyzedEmailCount);
        Assert.Equal(AnalysisPrompt.Version, t.PromptVersion);
    }

    [Fact]
    public async Task Rebuilding_threads_without_changes_keeps_the_analysis()
    {
        using var env = await SeedAsync();
        await AnalyseAsync(env.Ws);
        env.Pipeline.BuildThreads(null);
        env.Pipeline.Classify(null, CancellationToken.None);
        Assert.Equal(AnalysisStatus.Done, env.Ws.Repo.QueryThreads().Single().AnalysisStatus);
        Assert.Equal(0, env.Ws.Repo.GetPendingVolume().Threads);
    }

    [Fact]
    public async Task Purging_the_first_email_keeps_thread_id_and_analysis()
    {
        using var env = await SeedAsync();
        var ws = env.Ws;
        await AnalyseAsync(ws, id => id == 1 ? 1 : 5);                               // email 1 (smallest id) → DELETE
        var id = ws.Repo.QueryThreads().Single().Id;
        Assert.Equal(1, new ExportService(ws.Repo, ws.Workspace).PurgeDeleted());

        env.Pipeline.BuildThreads(null);
        env.Pipeline.Classify(null, CancellationToken.None);
        var t = ws.Repo.QueryThreads().Single();
        Assert.Equal(id, t.Id);
        Assert.Equal(AnalysisStatus.Done, t.AnalysisStatus);
        Assert.Equal(1, t.EmailCount);
    }

    [Fact]
    public async Task Purged_emails_are_not_resurrected_by_a_rescan()
    {
        using var env = await SeedAsync();
        var ws = env.Ws;
        await AnalyseAsync(ws, id => id == 1 ? 5 : 1);
        new ExportService(ws.Repo, ws.Workspace).PurgeDeleted();
        // The same mail found again in another backup of the archive.
        var other = Path.Combine(ws.Root, "backup.pst");
        File.WriteAllText(other, "y");
        var f = new FakeMailSourceFactory();
        f.Sources[other] = new FakeMailSource(other, new() { ["Old"] = env.Src.Folders["Inbox"].ToList() });
        var p = new IngestionPipeline(ws.Repo, ws.Workspace, f);
        await p.IngestAsync([other], null, null, CancellationToken.None);
        p.BuildThreads(null);
        Assert.Equal(1, ws.Repo.GetStats().Emails);
        Assert.Equal(AnalysisStatus.Done, ws.Repo.QueryThreads().Single().AnalysisStatus);
    }

    [Fact]
    public async Task Emails_the_model_skips_are_kept_and_flagged()
    {
        using var env = await SeedAsync();
        var ws = env.Ws;
        // The model never scores email 2.
        var client = new FakeChatClient(p => FakeChatClient.Analysis(p.Replace("=== EmailId: 2 ===", "=== Email: 2 ==="), _ => 5));
        var settings = new AiProviderSettings { Provider = AiProvider.OpenAICompatible, Model = "fake" };
        var svc = new AnalysisService(ws.Repo) { RateLimitBackoff = [] };
        await svc.RunAsync(new ChatClientThreadAnalyzer(client, settings), 1, null, null, null, CancellationToken.None);

        var a = ws.Repo.GetThreadEmailsWithAssessments(ws.Repo.QueryThreads().Single().Id).Single(e => e.Email.Id == 2).Assessment!;
        Assert.True(a.IsDefaultKeep);
        Assert.Equal(Disposition.Keep, a.AiDisposition);
        Assert.Equal("ai", ws.Repo.GetThreadEmailsWithAssessments(ws.Repo.QueryThreads().Single().Id).Single(e => e.Email.Id == 1).Assessment!.Source);
    }
}
