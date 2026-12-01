using Dapper;
using MailVault.Core.Analysis;
using MailVault.Core.Domain;
using MailVault.Core.Ingestion;
using MailVault.Tests.Analysis;

namespace MailVault.Tests.Agent;

/// <summary>
/// The scoring queue as an agent session meets it: claims limited to the user's scope, threads handed back that do not come
/// straight back, long threads scored in parts, and emails an "always delete" rule decides never reaching the AI.
/// </summary>
public class ClaimQueueTests
{
    private static readonly DateTime T = new(2024, 6, 3, 2, 0, 0, DateTimeKind.Utc);

    /// <summary>One thread per (client domain, index); <paramref name="extra"/> adds messages to the ingested set.</summary>
    private static async Task<TempWorkspace> SeedAsync(int threadsPerClient = 2, int emailsPerThread = 2, Action<List<SourceMessage>>? extra = null)
    {
        var ws = new TempWorkspace();
        ws.Repo.SaveRules(new RuleSet
        {
            InternalDomains = [new() { Domain = "acmefirm.com" }],
            ClientDomains = [new() { Domain = "abc.com.vn", ClientName = "ABC" }, new() { Domain = "delta.vn", ClientName = "Delta" }],
        });
        var path = Path.Combine(ws.Root, "a.pst");
        File.WriteAllText(path, "x");
        var mails = new List<SourceMessage>();
        var n = 0;
        foreach (var domain in new[] { "abc.com.vn", "delta.vn" })
            for (int t = 0; t < threadsPerClient; t++, n++)
                for (int i = 0; i < emailsPerThread; i++)
                {
                    var key = $"{domain}-{t}-{i}";
                    mails.Add(Mail.Msg(key, (i == 0 ? "" : "RE: ") + $"Hồ sơ thuế {domain} {t}", i % 2 == 0 ? $"ketoan@{domain}" : "an@acmefirm.com",
                        i % 2 == 0 ? "an@acmefirm.com" : $"ketoan@{domain}", T.AddDays(n).AddMinutes(i), $"Nội dung {key}.",
                        $"<{key}@x>", i == 0 ? null : $"<{domain}-{t}-{i - 1}@x>"));
                }
        extra?.Invoke(mails);
        var f = new FakeMailSourceFactory();
        f.Sources[path] = new FakeMailSource(path, new() { ["Inbox"] = mails });
        var p = new IngestionPipeline(ws.Repo, ws.Workspace, f);
        await p.IngestAsync([path], null, null, CancellationToken.None);
        p.BuildThreads(null);
        p.Classify(null, CancellationToken.None);
        return ws;
    }

    [Fact]
    public async Task A_claim_stays_within_the_client_project_or_threads_asked_for()
    {
        using var ws = await SeedAsync();
        var bridge = new AgentBridge(ws.Repo);

        var delta = bridge.ClaimIn(10, new ClaimFilter(Client: "delt"), "a", maxChars: 400_000);
        Assert.Equal(2, delta.Threads.Count);
        Assert.All(delta.Threads, t => Assert.Equal("Delta", ws.Repo.GetThread(t.ThreadId)!.ClientName));
        Assert.Equal(0, delta.RemainingPending);                          // the count follows the filter, not the whole queue

        var abcIds = ws.Repo.QueryThreads().Where(t => ws.Repo.GetThread(t.Id)!.ClientName == "ABC").Select(t => t.Id).ToList();
        var one = bridge.ClaimIn(10, new ClaimFilter(ThreadIds: [abcIds[1]]), "a", maxChars: 400_000);
        Assert.Equal([abcIds[1]], one.Threads.Select(t => t.ThreadId));
        Assert.Equal(0, one.RemainingPending);
    }

    [Fact]
    public async Task A_released_thread_waits_behind_the_others_and_is_still_offered_when_nothing_else_is_left()
    {
        using var ws = await SeedAsync(threadsPerClient: 1);
        var bridge = new AgentBridge(ws.Repo);

        var first = Assert.Single(bridge.Claim(1, null, "a").Threads);
        Assert.Contains("too_long", bridge.Release([first.ThreadId], "too_long"));

        var claim = bridge.Claim(1, null, "a");
        Assert.NotEqual(first.ThreadId, Assert.Single(claim.Threads).ThreadId);   // not handed straight back
        Assert.Equal(0, claim.RemainingPending);
        Assert.Equal(1, claim.Deferred);
        Assert.Contains("Deferred: 1", AgentBridge.FormatText(claim));

        Assert.Equal(first.ThreadId, Assert.Single(bridge.Claim(1, null, "b").Threads).ThreadId);   // the only one left
        using var c = ws.Repo.Db.Open();
        Assert.Equal(1, c.ExecuteScalar<int>("SELECT claim_releases FROM threads WHERE id=@id", new { id = first.ThreadId }));
    }

    [Fact]
    public async Task A_stale_session_cannot_overwrite_a_thread_claimed_again_by_another()
    {
        using var ws = await SeedAsync(threadsPerClient: 1);
        var bridge = new AgentBridge(ws.Repo);
        var mine = bridge.Claim(1, null, "session-a").Threads.Single();
        using (var c = ws.Repo.Db.Open())   // session A is slow: its lease runs out
            c.Execute("UPDATE threads SET lease_until_utc=@past WHERE id=@id", new { past = DateTime.UtcNow.AddMinutes(-1), id = mine.ThreadId });
        var theirs = bridge.ClaimIn(1, new ClaimFilter(ThreadIds: [mine.ThreadId]), "session-b").Threads.Single();
        Assert.Equal(mine.ThreadId, theirs.ThreadId);

        var late = bridge.Submit(mine.ThreadId, FakeAgent.Analysis(mine.Prompt, _ => 1), "session-a");
        Assert.StartsWith("ERROR", late);
        Assert.StartsWith("OK", bridge.Submit(theirs.ThreadId, FakeAgent.Analysis(theirs.Prompt, _ => 5), "session-b"));
    }

    [Fact]
    public async Task A_thread_longer_than_one_part_is_scored_in_parts_until_done()
    {
        const int total = AnalysisService.MaxEmailsPerPart + 12;
        using var ws = await SeedAsync(threadsPerClient: 0, extra: mails =>
        {
            for (int i = 0; i < total; i++)
                mails.Add(Mail.Msg($"long-{i}", (i == 0 ? "" : "RE: ") + "Hồ sơ hoàn thuế", i % 2 == 0 ? "ketoan@abc.com.vn" : "an@acmefirm.com",
                    i % 2 == 0 ? "an@acmefirm.com" : "ketoan@abc.com.vn", T.AddHours(i), $"Ý kiến số {i}.", $"<long-{i}@x>",
                    i == 0 ? null : $"<long-{i - 1}@x>"));
        });
        var bridge = new AgentBridge(ws.Repo);

        var part1 = Assert.Single(bridge.Claim(1, null, "a", maxChars: 400_000).Threads);
        Assert.Equal(AnalysisService.MaxEmailsPerPart, part1.EmailIds.Count);
        Assert.Contains("LONG THREAD, PART 1", part1.Prompt);
        Assert.StartsWith("OK", bridge.Submit(part1.ThreadId, FakeAgent.Analysis(part1.Prompt, _ => 4)));
        Assert.Equal(AnalysisStatus.NeedsUpdate, ws.Repo.GetThread(part1.ThreadId)!.AnalysisStatus);

        var part2 = Assert.Single(bridge.Claim(1, null, "a", maxChars: 400_000).Threads);
        Assert.Equal(12, part2.EmailIds.Count);
        Assert.Contains("INCREMENTAL UPDATE", part2.Prompt);
        Assert.StartsWith("OK", bridge.Submit(part2.ThreadId, FakeAgent.Analysis(part2.Prompt, _ => 4)));
        Assert.Equal(AnalysisStatus.Done, ws.Repo.GetThread(part1.ThreadId)!.AnalysisStatus);
        Assert.Equal(total, ws.Repo.GetAssessedEmailIds(part1.ThreadId).Count);

        // re-scoring (e.g. after a rubric change) must send BOTH parts again, not stop after the first one
        new MailVault.Core.Agent.WorkspaceOperations(ws.Repo, ws.Workspace).ReanalyzeThreads([part1.ThreadId]);
        var again1 = Assert.Single(bridge.Claim(1, null, "a", maxChars: 400_000).Threads);
        Assert.Equal(AnalysisService.MaxEmailsPerPart, again1.EmailIds.Count);
        Assert.StartsWith("OK", bridge.Submit(again1.ThreadId, FakeAgent.Analysis(again1.Prompt, _ => 2)));
        Assert.Equal(AnalysisStatus.NeedsUpdate, ws.Repo.GetThread(part1.ThreadId)!.AnalysisStatus);
        var again2 = Assert.Single(bridge.Claim(1, null, "a", maxChars: 400_000).Threads);
        Assert.Equal(12, again2.EmailIds.Count);
        Assert.StartsWith("OK", bridge.Submit(again2.ThreadId, FakeAgent.Analysis(again2.Prompt, _ => 2)));
        Assert.Equal(AnalysisStatus.Done, ws.Repo.GetThread(part1.ThreadId)!.AnalysisStatus);
        using var c = ws.Repo.Db.Open();
        Assert.Equal(0, c.ExecuteScalar<int>("SELECT COUNT(*) FROM assessments WHERE source='stale' OR retention_score<>2"));
    }

    [Fact]
    public async Task Emails_an_always_delete_rule_matches_are_decided_without_the_ai_until_the_rule_goes()
    {
        using var ws = await SeedAsync(threadsPerClient: 1, extra: mails =>
        {
            // a mail-gateway notice inside the ABC thread, and a thread of notices only
            mails.Add(Mail.Msg("hold-1", "RE: Hồ sơ thuế abc.com.vn 0", "noreply@mailgate.vn", "an@acmefirm.com", T.AddMinutes(30),
                "Thư của bạn đang chờ duyệt.", "<hold-1@x>", "<abc.com.vn-0-1@x>"));
            mails.Add(Mail.Msg("hold-2", "Thông báo giữ thư", "noreply@mailgate.vn", "ketoan@abc.com.vn", T.AddDays(9),
                "Thư đang chờ duyệt.", "<hold-2@x>"));
        });
        var abc = ws.Repo.QueryThreads().First(t => ws.Repo.GetThread(t.Id)!.ClientName == "ABC" && t.EmailCount == 3);
        var before = ws.Repo.GetPendingVolume().Emails;

        var rule = RetentionRules.Add(ws.Repo, Disposition.Delete, "sender", "mailgate.vn", "notifications");
        Assert.Equal(before - 2, ws.Repo.GetPendingVolume().Emails);                      // never sent: not in the estimate either
        Assert.Equal(2, ws.Repo.CountRuleDecided());
        var noticesOnly = ws.Repo.QueryThreads().Single(t => t.Subject.Contains("giữ thư"));
        Assert.Equal(AnalysisStatus.Done, ws.Repo.GetThread(noticesOnly.Id)!.AnalysisStatus);   // nothing left for the AI

        var bridge = new AgentBridge(ws.Repo);
        var t = bridge.ClaimIn(1, new ClaimFilter(ThreadIds: [abc.Id]), "a").Threads.Single();
        Assert.Equal(2, t.EmailIds.Count);
        Assert.Contains("decided by the owner's retention rules", t.Prompt);
        Assert.DoesNotContain("chờ duyệt", t.Prompt);
        Assert.StartsWith("OK", bridge.Submit(t.ThreadId, FakeAgent.Analysis(t.Prompt, _ => 1)));
        Assert.Equal(AnalysisStatus.Done, ws.Repo.GetThread(abc.Id)!.AnalysisStatus);

        ws.Repo.ApplyThreshold(1);                                                    // a new threshold leaves rule decisions alone
        var notice = ws.Repo.GetThreadEmailsWithAssessments(abc.Id).Single(e => e.Email.SenderAddress == "noreply@mailgate.vn").Assessment!;
        Assert.Equal(EmailAssessment.SourceRule, notice.Source);
        Assert.Equal(Disposition.Delete, notice.EffectiveDisposition);

        Assert.True(RetentionRules.Remove(ws.Repo, rule.Id));                           // without the rule the AI scores them
        Assert.Equal(0, ws.Repo.CountRuleDecided());
        Assert.Equal(AnalysisStatus.NeedsUpdate, ws.Repo.GetThread(abc.Id)!.AnalysisStatus);
        var again = bridge.ClaimIn(1, new ClaimFilter(ThreadIds: [abc.Id]), "a").Threads.Single();
        Assert.Single(again.EmailIds);
        Assert.Contains("chờ duyệt", again.Prompt);
    }

    [Fact]
    public async Task Scoring_can_write_the_insight_in_the_same_call_without_ever_losing_the_scores()
    {
        using var ws = await SeedAsync(threadsPerClient: 1);
        var bridge = new AgentBridge(ws.Repo);
        var insights = new MailVault.Core.Knowledge.InsightService(ws.Repo);
        Assert.True(bridge.CombineInsights);                                            // on by default
        Assert.Contains("\"Insight\"", bridge.Instructions);

        var claim = bridge.Claim(2, null, "a", maxChars: 400_000);
        Assert.Equal(2, claim.Threads.Count);
        var (good, bad) = (claim.Threads[0], claim.Threads[1]);

        ThreadAnalysis With(AgentBridge.ClaimedThread t, long citedEmail) => new()
        {
            ProblemContext = "Hồ sơ thuế.", ProfessionalExchange = ["Đã nhận hồ sơ"],
            EmailAssessments = t.EmailIds.Select(id => new EmailAssessmentDto { EmailId = id, RetentionScore = 5, Disposition = "KEEP", Rationale = "x" }).ToList(),
            Insight = new() { Issue = "Khách hàng gửi hồ sơ thuế.", Topics = ["hồ sơ thuế"], Facts = [new() { Kind = "deliverable", Text = "Gửi hồ sơ", EmailId = citedEmail }] },
        };

        Assert.Contains("Insight saved", bridge.Submit(good.ThreadId, With(good, good.EmailIds[0])));
        Assert.NotNull(insights.Get(good.ThreadId));

        // A fact citing an email of another thread: scores saved, insight not, the thread waits for the insight pass.
        var reply = bridge.Submit(bad.ThreadId, With(bad, good.EmailIds[0]));
        Assert.StartsWith("OK", reply);
        Assert.Contains("Insight NOT saved", reply);
        Assert.Null(insights.Get(bad.ThreadId));
        Assert.Equal(1, insights.Progress().Pending);                                    // only the bad one is left

        ws.Repo.SetSetting(MailVault.Core.Setup.WorkspaceSettings.CombineInsights, "false");
        Assert.DoesNotContain("\"Insight\"", bridge.Instructions);
    }
}
