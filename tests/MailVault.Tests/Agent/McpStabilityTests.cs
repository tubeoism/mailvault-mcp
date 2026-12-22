using Dapper;
using MailVault.Core.Agent;
using MailVault.Core.Analysis;
using MailVault.Core.Domain;
using MailVault.Core.Ingestion;
using MailVault.Core.Knowledge;
using MailVault.Tests.Analysis;

namespace MailVault.Tests.Agent;

/// <summary>
/// What an agent session needs from the MCP tools to stay usable on a large workspace: claims that fit the agent's tool-result
/// limit, look-ups that read indexes instead of bodies, and submissions that do not rebuild the prompt.
/// </summary>
public class McpStabilityTests
{
    private static readonly DateTime T = new(2024, 6, 3, 2, 0, 0, DateTimeKind.Utc);

    private static async Task<(TempWorkspace Ws, IngestionPipeline P, FakeMailSourceFactory F, string Path)> SeedAsync(int threads = 3, int emailsPerThread = 4, int bodyChars = 6_000)
    {
        var ws = new TempWorkspace();
        ws.Repo.SaveRules(new RuleSet { InternalDomains = [new() { Domain = "acmefirm.com" }], ClientDomains = [new() { Domain = "abc.com.vn", ClientName = "ABC" }] });
        var path = Path.Combine(ws.Root, "a.pst");
        File.WriteAllText(path, "x");
        var mails = new List<SourceMessage>();
        for (int t = 0; t < threads; t++)
            for (int i = 0; i < emailsPerThread; i++)
            {
                var from = i % 2 == 0 ? "ketoan@abc.com.vn" : "an@acmefirm.com";
                var to = i % 2 == 0 ? "an@acmefirm.com" : "ketoan@abc.com.vn";
                var body = $"Hồ sơ quyết toán số {t}-{i}. " + string.Concat(Enumerable.Repeat("Nội dung chi tiết về thuế. ", bodyChars / 27));
                mails.Add(Mail.Msg($"{t}-{i}", (i == 0 ? "" : "RE: ") + $"Quyết toán thuế {t}", from, to, T.AddDays(t).AddHours(i), body,
                    $"<m{t}-{i}@x>", i == 0 ? null : $"<m{t}-{i - 1}@x>"));
            }
        var f = new FakeMailSourceFactory();
        f.Sources[path] = new FakeMailSource(path, new() { ["Inbox"] = mails });
        var p = new IngestionPipeline(ws.Repo, ws.Workspace, f);
        await p.IngestAsync([path], null, null, CancellationToken.None);
        p.BuildThreads(null);
        p.Classify(null, CancellationToken.None);
        return (ws, p, f, path);
    }

    private static async Task RescanAsync(IngestionPipeline p, string path, int n)
    {
        File.WriteAllText(path, Guid.NewGuid().ToString());
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(n));
        await p.IngestAsync([path], null, null, CancellationToken.None);
        p.BuildThreads(null);
        p.Classify(null, CancellationToken.None);
    }

    [Fact]
    public async Task A_claim_fits_its_character_budget_and_returns_the_rest_to_the_queue()
    {
        var (ws, _, _, _) = await SeedAsync();
        using var _ws = ws;
        var bridge = new AgentBridge(ws.Repo);

        var claim = bridge.Claim(3, null, "a", maxChars: 30_000);
        var text = AgentBridge.FormatText(claim);
        Assert.True(text.Length <= 30_000 + 2_000, $"claim text was {text.Length} chars");   // headers of the text layout only
        Assert.Single(claim.Threads);                         // each thread is ~24k chars: only one fits beside the rubric
        Assert.Equal(2, new AgentBridge(ws.Repo).Claim(3, null, "b", maxChars: 400_000).Threads.Count);   // the others went back at once

        Assert.Contains("##### INSTRUCTIONS", text);
        Assert.Contains($"##### THREAD {claim.Threads[0].ThreadId}", text);
        Assert.Contains("EmailIds to assess (exactly one entry each): " + string.Join(", ", claim.Threads[0].EmailIds), text);
        Assert.DoesNotContain("##### INSTRUCTIONS", AgentBridge.FormatText(bridge.Claim(1, null, "a", withInstructions: false)));
    }

    [Fact]
    public async Task A_thread_larger_than_the_budget_is_cut_but_keeps_every_email_and_is_recorded_as_truncated()
    {
        var (ws, _, _, _) = await SeedAsync(threads: 1, emailsPerThread: 6, bodyChars: 10_000);
        using var _ws = ws;
        var bridge = new AgentBridge(ws.Repo);

        var t = Assert.Single(bridge.Claim(1, null, "a", maxChars: 20_000).Threads);
        Assert.True(t.Truncated);
        Assert.True(t.Prompt.Length <= 20_000, $"prompt was {t.Prompt.Length} chars");
        Assert.Equal(6, t.EmailIds.Count);
        Assert.Equal(t.EmailIds, FakeAgent.EmailIds(t.Prompt));

        Assert.StartsWith("OK:", bridge.Submit(t.ThreadId, FakeAgent.Analysis(t.Prompt, _ => 4)));
        using var c = ws.Repo.Db.Open();
        Assert.Equal(1, c.ExecuteScalar<int>("SELECT COUNT(*) FROM threads WHERE id=@id AND analysis_status=2", new { id = t.ThreadId }));
        Assert.True(c.ExecuteScalar<bool>("SELECT truncated FROM threads WHERE id=@id", new { id = t.ThreadId }));
    }

    [Fact]
    public async Task Submit_expects_only_the_new_emails_of_an_updated_thread_without_rebuilding_the_prompt()
    {
        var (ws, p, f, path) = await SeedAsync(threads: 1, emailsPerThread: 2, bodyChars: 200);
        using var _ws = ws;
        FakeAgent.AnalyseAll(ws.Repo, _ => 4);
        var id = ws.Repo.QueryThreads().Single().Id;

        f.Sources[path].Folders["Inbox"].Add(Mail.Msg("0-2", "RE: Quyết toán thuế 0", "ketoan@abc.com.vn", "an@acmefirm.com", T.AddHours(5), "Bổ sung.", "<m0-2@x>", "<m0-1@x>"));
        await RescanAsync(p, path, 1);

        var (emailIds, incremental, threadEmailIds) = new AnalysisService(ws.Repo).Expected(id)!.Value;
        Assert.True(incremental);
        Assert.Single(emailIds);
        Assert.Equal(ws.Repo.GetThreadEmailIds(id), threadEmailIds);
        Assert.Equal(new AnalysisService(ws.Repo).BuildPrompt(id)!.Value.EmailIds, emailIds);
    }

    [Fact]
    public async Task A_prompt_reads_the_full_text_only_where_it_shows_it()
    {
        var (ws, _, _, _) = await SeedAsync();
        using var _ws = ws;
        var id = ws.Repo.QueryThreads().First().Id;
        var t = ws.Repo.GetThread(id)!;
        using var c = ws.Repo.Db.Open();
        foreach (var first in new[] { "Xem bên dưới.", new string('x', 399), new string('x', 400) })
        {
            Dapper.SqlMapper.Execute(c, "UPDATE emails SET body_delta=@first, body_text=@full WHERE id=(SELECT id FROM emails WHERE thread_id=@id ORDER BY sent_utc, id LIMIT 1)",
                new { id, first, full = first + "\n\nFrom: cfo@delta.vn\n" + new string('y', 900) });
            var full = ws.Repo.GetThreadEmails(id, c);
            var lean = ws.Repo.GetThreadEmailsForPrompt(id, c);
            Assert.Equal(AnalysisPrompt.Build(t, full, null).Text, AnalysisPrompt.Build(t, lean, null).Text);
            Assert.All(lean.Skip(1), e => Assert.Equal("", e.BodyText));
        }
    }

    [Fact]
    public async Task Insight_claims_fit_their_budget()
    {
        var (ws, _, _, _) = await SeedAsync();
        using var _ws = ws;
        FakeAgent.AnalyseAll(ws.Repo, _ => 5);
        var svc = new InsightService(ws.Repo);
        var claim = svc.Claim(3, null, null, "a", maxChars: 30_000);
        Assert.Single(claim.Threads);
        Assert.True(claim.Instructions.Length + claim.Threads.Sum(t => t.Prompt.Length) <= 30_000 + 8_000);
        Assert.Equal(2, new InsightService(ws.Repo).Claim(3, null, null, "b", maxChars: 1_000_000).Threads.Count);
    }

    [Fact]
    public async Task Domain_list_follows_new_emails_and_tag_changes()
    {
        var (ws, p, f, path) = await SeedAsync(threads: 1, emailsPerThread: 2, bodyChars: 200);
        using var _ws = ws;
        var ops = new WorkspaceOperations(ws.Repo, ws.Workspace);
        Assert.Equal(ParticipantTagName("CLIENT"), ops.ListDomains(minEmails: 1, search: "abc").Single().CurrentTag);
        Assert.Empty(ops.ListDomains(minEmails: 1, search: "delta"));

        ops.TagParticipants([new TagItem("abc.com.vn", "NEUTRAL")]);                 // rules change, emails do not
        Assert.Equal(ParticipantTagName("NEUTRAL"), ops.ListDomains(minEmails: 1, search: "abc").Single().CurrentTag);

        f.Sources[path].Folders["Inbox"].Add(Mail.Msg("n", "Chào giá", "sales@delta.vn", "an@acmefirm.com", T.AddDays(9), "Chào giá dịch vụ.", "<n@d>"));
        await RescanAsync(p, path, 1);
        var delta = Assert.Single(ops.ListDomains(minEmails: 1, search: "delta"));      // the cached list was refreshed
        Assert.Equal(1, delta.Emails);
    }

    private static MailVault.Core.Classification.ParticipantTag ParticipantTagName(string tag) =>
        tag == "CLIENT" ? MailVault.Core.Classification.ParticipantTag.Client : MailVault.Core.Classification.ParticipantTag.Neutral;

    [Fact]
    public async Task Email_look_ups_filter_by_people_and_by_words()
    {
        var (ws, _, _, _) = await SeedAsync(threads: 2, emailsPerThread: 2, bodyChars: 200);
        using var _ws = ws;
        var ops = new WorkspaceOperations(ws.Repo, ws.Workspace);
        Assert.Equal(2, ops.SearchEmails(sender: "ketoan@abc").Total);
        Assert.Equal(4, ops.SearchEmails(domain: "abc.com.vn").Total);
        var hits = ops.SearchEmails(text: "quyết toán số 1-1");
        Assert.Contains(hits.Items, h => h.Snippet.Contains("1-1", StringComparison.Ordinal) || h.Subject.Contains('1'));
        Assert.Equal(2, ops.SearchEmails(text: "quyet toan", sender: "an@acmefirm").Total);
        var newest = ops.SearchEmails(domain: "abc.com.vn", limit: 1).Items.Single();
        Assert.Equal(T.AddDays(1).AddHours(1), newest.Sent);
    }
}
