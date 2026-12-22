using System.Text.Json;
using MailVault.Core.Agent;
using MailVault.Core.Domain;
using MailVault.Core.Ingestion;
using MailVault.Core.Setup;

namespace MailVault.Tests.Agent;

public class OverviewTests
{
    private static readonly DateTime T = new(2024, 9, 2, 2, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = new(2026, 11, 28, 10, 0, 0, DateTimeKind.Utc);

    private static async Task<(TempWorkspace Ws, WorkspaceOperations Ops)> SeedAsync()
    {
        var ws = new TempWorkspace();
        ws.Repo.SaveRules(new RuleSet { InternalDomains = [new() { Domain = "acmefirm.com" }], ClientDomains = [new() { Domain = "abc.com.vn", ClientName = "ABC" }] });
        var path = Path.Combine(ws.Root, "a.pst");
        File.WriteAllText(path, "x");
        var f = new FakeMailSourceFactory();
        f.Sources[path] = new FakeMailSource(path, new()
        {
            ["Inbox"] =
            [
                Mail.Msg("1", "Hợp đồng dịch vụ", "ketoan@abc.com.vn", "an@acmefirm.com", T, "Gửi hợp đồng.", "<a1@x>"),
                Mail.Msg("2", "RE: Hợp đồng dịch vụ", "an@acmefirm.com", "ketoan@abc.com.vn", T.AddHours(1), "Đã nhận.", "<a2@x>", "<a1@x>"),
                Mail.Msg("3", "Họp nội bộ", "an@acmefirm.com", "binh@acmefirm.com", T, "Họp 9h.", "<h1@x>"),
            ],
        });
        var p = new IngestionPipeline(ws.Repo, ws.Workspace, f);
        await p.IngestAsync([path], null, null, CancellationToken.None);
        p.BuildThreads(null);
        p.Classify(null, CancellationToken.None);
        return (ws, new WorkspaceOperations(ws.Repo, ws.Workspace) { Channel = () => "claude-code" });
    }

    private static JsonElement Json(object? data) => JsonSerializer.SerializeToElement(data);

    private static readonly string[] NeedsUser = ["setup", "semantic_setup", "review", "profiles", "cleanup"];

    [Fact]
    public async Task Overview_counts_the_vault_and_only_marks_safe_work_as_unattended()
    {
        var (ws, ops) = await SeedAsync();
        using var _ = ws;
        var r = ops.Overview();
        var d = Json(r.Data);
        var analysisService = new MailVault.Core.Analysis.AnalysisService(ws.Repo);
        foreach (var (g, e) in analysisService.EstimateByGroup()) Assert.Equal(analysisService.Estimate(g), e);
        Assert.Equal(analysisService.Estimate().Emails, analysisService.EstimateByGroup().Values.Sum(e => e.Emails));
        Assert.DoesNotContain("Queues", JsonSerializer.Serialize(SetupStatus.Compute(ws.Repo)));     // for callers, not for the AI
        var stats = ws.Repo.GetStats();
        Assert.Equal(stats.Emails, d.GetProperty("Vault").GetProperty("Emails").GetInt64());
        Assert.Equal(stats.Threads, d.GetProperty("Vault").GetProperty("Threads").GetInt64());

        var recs = d.GetProperty("Recommendations").EnumerateArray().ToList();
        var analysis = Assert.Single(recs, x => x.GetProperty("Id").GetString() == "analysis");
        Assert.True(analysis.GetProperty("Unattended").GetBoolean());
        Assert.True(analysis.GetProperty("EstimatedTokens").GetInt64() > 0);
        Assert.All(recs.Where(x => NeedsUser.Contains(x.GetProperty("Id").GetString())), x => Assert.False(x.GetProperty("Unattended").GetBoolean()));
        Assert.False(d.GetProperty("Autorun").GetProperty("Settings").GetProperty("Enabled").GetBoolean());   // off by default
        Assert.Contains(r.NextSteps!, s => s.Contains("autorun.enabled", StringComparison.Ordinal));
    }

    private static AutorunSettings On(int window = 70, int reserve = 20) => new(true, ["analysis", "insights"], window, reserve, 60, 3);

    [Fact]
    public void Policy_respects_the_window_the_weekly_reserve_and_the_switch()
    {
        Assert.False(AutorunPolicy.Decide(On() with { Enabled = false }, new(10, 10, null), Now).Proceed);
        Assert.False(AutorunPolicy.Decide(On() with { Tasks = [] }, new(10, 10, null), Now).Proceed);
        Assert.False(AutorunPolicy.Decide(On(), new(70, 10, null), Now).Proceed);                 // window at its limit
        Assert.False(AutorunPolicy.Decide(On(), new(10, 80, Now.AddDays(2)), Now).Proceed);       // 20% kept for the user
        var ok = AutorunPolicy.Decide(On(), new(10, 79, Now.AddDays(2)), Now);
        Assert.True(ok.Proceed);
        Assert.Equal(80, ok.StopAtWeeklyPercent);
        Assert.Equal(60, ok.MaxMinutes);

        var nearReset = AutorunPolicy.Decide(On(), new(10, 85, Now.AddHours(6)), Now);           // reserve released before the reset
        Assert.True(nearReset.Proceed);
        Assert.Equal(AutorunPolicy.ReleasedWeeklyCap, nearReset.StopAtWeeklyPercent);
        Assert.False(AutorunPolicy.Decide(On(), new(10, 96, Now.AddHours(6)), Now).Proceed);

        var unknown = AutorunPolicy.Decide(On(), null, Now);
        Assert.True(unknown.Proceed);
        Assert.Equal(AutorunPolicy.UnknownUsageMinutes, unknown.MaxMinutes);
    }

    [Fact]
    public async Task Runs_are_recorded_closed_when_refused_and_give_a_measured_cost()
    {
        var (ws, ops) = await SeedAsync();
        using var _ = ws;
        var refused = Json(ops.RecordAutorun("start", null, new(5, 5, null), null, null, 0, 0, 0, null, null, Now).Data);
        Assert.False(refused.GetProperty("Proceed").GetBoolean());                                // autorun.enabled is false
        var closed = Assert.Single(ops.AutorunRuns());
        Assert.NotNull(closed.FinishedUtc);
        Assert.Equal("claude-code", closed.Channel);

        ws.Repo.SetSetting(WorkspaceSettings.AutorunEnabled, "true");
        var started = Json(ops.RecordAutorun("start", null, new(10, 30, Now.AddDays(3)), "{}", null, 0, 0, 0, null, null, Now).Data);
        Assert.True(started.GetProperty("Proceed").GetBoolean());
        var id = started.GetProperty("RunId").GetInt64();
        Assert.False(Json(ops.RecordAutorun("check", id, new(75, 30, null), null, null, 0, 0, 0, null, null, Now).Data).GetProperty("Proceed").GetBoolean());

        ops.RecordAutorun("finish", id, new(30, 34, null), "{}", null, 40, 300, 0, "budget", "test run", Now.AddMinutes(50));
        var run = ops.AutorunRuns().First();
        Assert.Equal(40, run.ThreadsDone);
        Assert.Equal("budget", run.StopReason);
        var cost = Json(WorkspaceOperations.AutorunCost(ops.AutorunRuns()));
        Assert.Equal(50.0, cost.GetProperty("WindowPercentPer100Threads").GetDouble());          // 20 points for 40 threads
        Assert.Throws<ArgumentException>(() => ops.RecordAutorun("finish", id, null, null, null, 0, 0, 0, null, null));   // already closed
        Assert.Throws<ArgumentException>(() => ops.RecordAutorun("pause", null, null, null, null, 0, 0, 0, null, null));
        Assert.Contains(ws.Repo.GetAuditLog(), a => a.Action == "autorun.finish");
    }

    [Fact]
    public void Autorun_task_list_is_validated_and_normalised()
    {
        var def = WorkspaceSettings.Find(WorkspaceSettings.AutorunTasks);
        Assert.Equal("insights,analysis", WorkspaceSettings.Normalize(def, " Insights, analysis ;insights"));
        Assert.Equal("", WorkspaceSettings.Normalize(def, ""));
        Assert.Throws<ArgumentException>(() => WorkspaceSettings.Normalize(def, "analysis,purge"));
        Assert.Throws<ArgumentException>(() => WorkspaceSettings.Normalize(WorkspaceSettings.Find(WorkspaceSettings.AutorunMaxAgents), "5"));
    }
}
