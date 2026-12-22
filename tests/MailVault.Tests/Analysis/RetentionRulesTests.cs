using MailVault.Core.Agent;
using MailVault.Core.Analysis;
using MailVault.Core.Domain;
using MailVault.Core.Ingestion;
using MailVault.Core.Setup;

namespace MailVault.Tests.Analysis;

public class RetentionRulesTests
{
    private static readonly DateTime T = new(2024, 3, 1, 2, 0, 0, DateTimeKind.Utc);

    /// <summary>One client thread (contract with a PDF, then a "thanks") and one newsletter thread; all scored 2 (DELETE).</summary>
    private static async Task<TempWorkspace> SeedAsync()
    {
        var ws = new TempWorkspace();
        ws.Repo.SaveRules(new RuleSet
        {
            InternalDomains = [new() { Domain = "acmefirm.com" }],
            ClientDomains = [new() { Domain = "abc.com.vn", ClientName = "ABC" }],
        });
        var f = new FakeMailSourceFactory();
        var path = Path.Combine(ws.Root, "a.pst");
        File.WriteAllText(path, "x");
        f.Sources[path] = new FakeMailSource(path, new()
        {
            ["Inbox"] =
            [
                Mail.Msg("1", "Hợp đồng dịch vụ 2024", "ceo@abc.com.vn", "an@acmefirm.com", T, "Gửi hợp đồng đã ký.", "<c1@abc>", attachments: ["HopDong_signed.pdf"]),
                Mail.Msg("2", "RE: Hợp đồng dịch vụ 2024", "an@acmefirm.com", "ceo@abc.com.vn", T.AddHours(1), "Cảm ơn anh.", "<c2@f>", "<c1@abc>"),
                Mail.Msg("3", "Bản tin thuế tháng 3", "news@mail.delta.vn", "an@acmefirm.com", T.AddDays(1), "Tin tức.", "<n1@delta>"),
            ],
        });
        var p = new IngestionPipeline(ws.Repo, ws.Workspace, f);
        await p.IngestAsync([path], null, null, CancellationToken.None);
        p.BuildThreads(null);
        p.Classify(null, CancellationToken.None);
        FakeAgent.AnalyseAll(ws.Repo, _ => 2);
        return ws;
    }

    private static Dictionary<string, Disposition> Final(TempWorkspace ws) =>
        ws.Repo.QueryThreads().SelectMany(t => ws.Repo.GetThreadEmailsWithAssessments(t.Id))
            .ToDictionary(x => x.Email.Subject + "|" + x.Email.SenderAddress, x => x.Assessment!.EffectiveDisposition);

    [Fact]
    public async Task Rules_decide_between_the_manual_choice_and_the_ai_score()
    {
        using var ws = await SeedAsync();
        Assert.All(Final(ws).Values, d => Assert.Equal(Disposition.Delete, d));

        var keepClient = RetentionRules.Add(ws.Repo, Disposition.Keep, "client", "ABC", null);
        var f = Final(ws);
        Assert.Equal(Disposition.Keep, f["Hợp đồng dịch vụ 2024|ceo@abc.com.vn"]);
        Assert.Equal(Disposition.Keep, f["RE: Hợp đồng dịch vụ 2024|an@acmefirm.com"]);
        Assert.Equal(Disposition.Delete, f["Bản tin thuế tháng 3|news@mail.delta.vn"]);

        // A manual decision still wins over a rule.
        var reply = ws.Repo.QueryThreads().SelectMany(t => ws.Repo.GetThreadEmailsWithAssessments(t.Id)).Single(x => x.Email.Subject.StartsWith("RE:"));
        ws.Repo.SetOverride(reply.Email.Id, Disposition.Delete);
        Assert.Equal(Disposition.Delete, Final(ws)["RE: Hợp đồng dịch vụ 2024|an@acmefirm.com"]);

        // Removing the rule gives the decision back to the AI score.
        Assert.True(RetentionRules.Remove(ws.Repo, keepClient.Id));
        Assert.Equal(Disposition.Delete, Final(ws)["Hợp đồng dịch vụ 2024|ceo@abc.com.vn"]);
        Assert.Contains(ws.Repo.GetAuditLog(20), a => a.Action == "retention_rule.add");
        Assert.Contains(ws.Repo.GetAuditLog(20), a => a.Action == "retention_rule.remove");
    }

    [Fact]
    public async Task Keep_wins_when_rules_disagree_and_each_kind_matches_what_it_says()
    {
        using var ws = await SeedAsync();
        ws.Repo.SetSetting("ai.threshold", "1");
        ws.Repo.SetThreshold(1);                                         // everything KEEP by score now

        RetentionRules.Add(ws.Repo, Disposition.Delete, "sender", "delta.vn", "newsletters");   // sub-domain mail.delta.vn
        RetentionRules.Add(ws.Repo, Disposition.Delete, "subject", "hop dong", null);           // accents ignored
        RetentionRules.Add(ws.Repo, Disposition.Keep, "attachment", "pdf", null);
        var f = Final(ws);
        Assert.Equal(Disposition.Delete, f["Bản tin thuế tháng 3|news@mail.delta.vn"]);
        Assert.Equal(Disposition.Keep, f["Hợp đồng dịch vụ 2024|ceo@abc.com.vn"]);            // KEEP (pdf) beats DELETE (subject)
        Assert.Equal(Disposition.Delete, f["RE: Hợp đồng dịch vụ 2024|an@acmefirm.com"]);

        Assert.Throws<ArgumentException>(() => RetentionRules.Add(ws.Repo, Disposition.Keep, "group", "CUSTOMER", null));
        Assert.Throws<ArgumentException>(() => RetentionRules.Add(ws.Repo, Disposition.Keep, "sender", "", null));
        Assert.Throws<ArgumentException>(() => RetentionRules.Add(ws.Repo, Disposition.Keep, "colour", "red", null));
    }

    [Fact]
    public async Task Group_rules_follow_a_manual_regrouping_and_purge_respects_rules()
    {
        using var ws = await SeedAsync();
        RetentionRules.Add(ws.Repo, Disposition.Keep, "group", "PROJECT", null);
        Assert.Equal(3, ws.Repo.GetDeletedEmails().Count);

        var newsletter = ws.Repo.QueryThreads().Single(t => t.Subject.StartsWith("Bản tin"));
        ws.Repo.SetThreadClassification([newsletter.Id], ThreadGroup.Project, null, "Thuế 2024", null, null);
        Assert.Equal(Disposition.Keep, Final(ws)["Bản tin thuế tháng 3|news@mail.delta.vn"]);
        Assert.Equal(2, ws.Repo.GetDeletedEmails().Count);                 // the kept email is no longer purgeable
    }

    [Fact]
    public void Custom_criteria_reach_the_prompt_and_change_the_prompt_version()
    {
        using var ws = new TempWorkspace();
        Assert.Equal(AnalysisPrompt.Version, AnalysisPrompt.EffectiveVersion(AnalysisRubric.Load(ws.Repo)));
        var prompt = AnalysisPrompt.BuildSystemPrompt(3, AnalysisRubric.Load(ws.Repo));
        Assert.Contains("     5 = Critical artifact", prompt);
        Assert.DoesNotContain("Additional criteria", prompt);

        ws.Repo.SetSetting(WorkspaceSettings.RubricLevel(5), "Hồ sơ quyết toán đã nộp, biên bản thanh tra.");
        ws.Repo.SetSetting(WorkspaceSettings.RubricExtra, "Email có tờ khai thuế đã nộp luôn được 5 điểm.");
        var rubric = AnalysisRubric.Load(ws.Repo);
        prompt = AnalysisPrompt.BuildSystemPrompt(4, rubric);
        Assert.Contains("     5 = Hồ sơ quyết toán đã nộp", prompt);
        Assert.Contains("     4 = High value", prompt);                  // untouched levels keep the built-in wording
        Assert.Contains("Email có tờ khai thuế đã nộp luôn được 5 điểm.", prompt);
        Assert.Contains("RetentionScore >= 4", prompt);
        Assert.StartsWith(AnalysisPrompt.Version + "+r", AnalysisPrompt.EffectiveVersion(rubric));
        Assert.Contains("Email có tờ khai thuế", new AgentBridge(ws.Repo).Instructions);
    }

    [Fact]
    public async Task Retention_rule_tools_list_add_and_remove()
    {
        using var ws = await SeedAsync();
        var ops = new WorkspaceOperations(ws.Repo, ws.Workspace);
        ops.SetRetentionRule("keep", "client", "ABC", "main client");
        var listed = System.Text.Json.JsonSerializer.Serialize(ops.ListRetentionRules(), AgentBridge.Json);
        Assert.Contains("\"Kind\": \"client\"", listed);
        Assert.Contains("manual override > retention rule", listed);
        var id = RetentionRules.List(ws.Repo).Single().Id;
        ops.RemoveRetentionRule(id);
        Assert.Empty(RetentionRules.List(ws.Repo));
        Assert.Throws<ArgumentException>(() => ops.RemoveRetentionRule(id));
        Assert.Throws<ArgumentException>(() => ops.SetRetentionRule("maybe", "client", "ABC", null));
    }

    [Fact]
    public async Task Clearing_a_manual_group_re_applies_the_rules_at_once()
    {
        using var ws = await SeedAsync();
        RetentionRules.Add(ws.Repo, Disposition.Keep, "group", "CLIENT", null);
        var news = ws.Repo.QueryThreads().Single(t => t.Subject.Contains("Bản tin"));
        ws.Repo.SetThreadClassification([news.Id], ThreadGroup.Client, "ABC", null, null, "test");
        Assert.Equal(Disposition.Keep, Final(ws)["Bản tin thuế tháng 3|news@mail.delta.vn"]);

        new WorkspaceOperations(ws.Repo, ws.Workspace).ClearThreadClassification([news.Id]);
        Assert.Equal(Disposition.Delete, Final(ws)["Bản tin thuế tháng 3|news@mail.delta.vn"]);   // no longer CLIENT
        Assert.Null(ws.Repo.GetThreadEmailsWithAssessments(news.Id).Single().Assessment!.RuleDisposition);
    }

    [Fact]
    public async Task An_incremental_update_keeps_the_older_criteria_version_of_the_thread()
    {
        using var ws = await SeedAsync();
        var id = ws.Repo.QueryThreads().First().Id;
        string Version()
        {
            using var c = ws.Repo.Db.Open();
            return Dapper.SqlMapper.ExecuteScalar<string>(c, "SELECT prompt_version FROM threads WHERE id=@id", new { id })!;
        }
        using (var c = ws.Repo.Db.Open())
            Dapper.SqlMapper.Execute(c, "UPDATE threads SET prompt_version='old' WHERE id=@id", new { id });

        ws.Repo.SaveAnalysis(id, "ctx", "[]", [], new MailVault.Core.Data.Repository.AnalysisMeta("claude-code", "new", false, Incremental: true));
        Assert.Equal("old", Version());                                    // still found by "re-score under the new criteria"
        Assert.True(new WorkspaceOperations(ws.Repo, ws.Workspace).RequeueOtherCriteria() > 0);

        ws.Repo.SaveAnalysis(id, "ctx", "[]", [], new MailVault.Core.Data.Repository.AnalysisMeta("claude-code", "new", false, Incremental: false));
        Assert.Equal("new", Version());                                    // a full analysis scores everything again
    }

    [Fact]
    public async Task Removing_an_always_delete_rule_keeps_the_manual_choice_and_asks_the_ai_again()
    {
        using var ws = new TempWorkspace();
        ws.Repo.SaveRules(new RuleSet { InternalDomains = [new() { Domain = "acmefirm.com" }] });
        var rule = RetentionRules.Add(ws.Repo, Disposition.Delete, "sender", "delta.vn", null);
        var f = new FakeMailSourceFactory();
        var path = Path.Combine(ws.Root, "a.pst");
        File.WriteAllText(path, "x");
        f.Sources[path] = new FakeMailSource(path, new()
        {
            ["Inbox"] =
            [
                Mail.Msg("1", "Bản tin 1", "news@delta.vn", "an@acmefirm.com", T, "Tin 1.", "<n1@delta>"),
                Mail.Msg("2", "Bản tin 2", "news@delta.vn", "an@acmefirm.com", T.AddDays(1), "Tin 2.", "<n2@delta>"),
            ],
        });
        var p = new IngestionPipeline(ws.Repo, ws.Workspace, f);
        await p.IngestAsync([path], null, null, CancellationToken.None);
        p.BuildThreads(null);
        p.Classify(null, CancellationToken.None);
        Assert.Equal(2, ws.Repo.CountRuleDecided());
        Assert.Equal(0, ws.Repo.GetPendingVolume().Emails);

        var kept = ws.Repo.QueryThreads().Single(t => t.Subject == "Bản tin 1");
        var email = ws.Repo.GetThreadEmailsWithAssessments(kept.Id).Single().Email.Id;
        ws.Repo.SetOverride(email, Disposition.Keep);
        RetentionRules.Remove(ws.Repo, rule.Id);

        var after = ws.Repo.GetThreadEmailsWithAssessments(kept.Id).Single().Assessment;
        Assert.NotNull(after);
        Assert.Equal(Disposition.Keep, after.OverrideDisposition);
        Assert.Null(after.RuleDisposition);
        Assert.Equal(2, ws.Repo.GetPendingVolume().Emails);                 // both go to the AI now
        Assert.Equal(2, ws.Repo.GetPendingVolume().Threads);

        FakeAgent.AnalyseAll(ws.Repo, _ => 1);
        after = ws.Repo.GetThreadEmailsWithAssessments(kept.Id).Single().Assessment!;
        Assert.Equal("ai", after.Source);
        Assert.Equal(Disposition.Keep, after.EffectiveDisposition);          // the hand-made choice still wins
        Assert.DoesNotContain(ws.Repo.GetDeletedEmails(), x => x.Id == email);
    }
}
