using MailVault.Core.Agent;
using MailVault.Core.Domain;
using MailVault.Core.Export;
using MailVault.Core.Setup;

namespace MailVault.Tests.Agent;

public class SetupTests
{
    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void An_empty_workspace_starts_with_the_firm_step_and_is_not_complete()
    {
        using var ws = new TempWorkspace();
        var report = SetupStatus.Compute(ws.Repo);
        Assert.False(report.Complete);
        Assert.Equal(SetupStatus.Firm, report.Next?.Id);
        Assert.Equal([SetupStatus.SearchIndex, SetupStatus.AttachmentText], report.Steps.Where(s => s.State == SetupStepState.Done).Select(s => s.Id));   // empty: indexed from the start
        Assert.Contains(report.Steps, s => s.Id == SetupStatus.Projects && !s.Required);
        Assert.All(report.Steps, s => Assert.False(string.IsNullOrWhiteSpace(s.Skill)));
    }

    [Fact]
    public void Steps_follow_the_data_and_the_users_decisions()
    {
        using var ws = new TempWorkspace();
        ws.Repo.SaveRules(new RuleSet { InternalDomains = [new() { Domain = "acmefirm.com" }] });
        ws.Repo.SetSetting(WorkspaceSettings.FirmName, "Acme Firm");
        var steps = SetupStatus.Compute(ws.Repo).Steps.ToDictionary(s => s.Id);
        Assert.Equal(SetupStepState.Done, steps[SetupStatus.Firm].State);
        Assert.Equal(SetupStepState.Done, steps[SetupStatus.InternalDomains].State);
        Assert.Equal(SetupStepState.Pending, steps[SetupStatus.Scan].State);

        SetupStatus.Acknowledge(ws.Repo, "projects", "skipped");
        SetupStatus.Acknowledge(ws.Repo, "threshold", "done");
        steps = SetupStatus.Compute(ws.Repo).Steps.ToDictionary(s => s.Id);
        Assert.Equal(SetupStepState.Skipped, steps[SetupStatus.Projects].State);
        Assert.Equal(SetupStepState.Done, steps[SetupStatus.Threshold].State);

        SetupStatus.Acknowledge(ws.Repo, "threshold", "pending");
        Assert.Equal(SetupStepState.Pending, SetupStatus.Compute(ws.Repo).Steps.Single(s => s.Id == SetupStatus.Threshold).State);

        Assert.Throws<ArgumentException>(() => SetupStatus.Acknowledge(ws.Repo, "threshold", "skipped"));   // required
        Assert.Throws<ArgumentException>(() => SetupStatus.Acknowledge(ws.Repo, "scan", "done"));           // follows from data
        Assert.Contains(ws.Repo.GetAuditLog(), a => a.Action == "setup.step" && a.EntityId == "projects");
    }

    [Fact]
    public void Settings_are_changed_only_with_the_token_of_the_previewed_request()
    {
        using var ws = new TempWorkspace();
        var ops = new WorkspaceOperations(ws.Repo, ws.Workspace);
        var changes = new Dictionary<string, string?> { ["firm.name"] = "Acme Firm", ["retention.purge_enabled"] = "no" };

        var preview = Assert.IsType<WritePreview>(ops.UpdateSettings(changes, null).Data);
        Assert.Equal("", WorkspaceSettings.Get(ws.Repo, WorkspaceSettings.FirmName));                // nothing written yet
        Assert.Equal(2, ((IReadOnlyList<SettingChange>)preview.Changes).Count);

        var other = new Dictionary<string, string?> { ["firm.name"] = "Delta" };
        Assert.Throws<ArgumentException>(() => ops.UpdateSettings(other, preview.ConfirmToken));      // different request
        Assert.Throws<ArgumentException>(() => ops.UpdateSettings(changes, preview.ConfirmToken));    // token was consumed

        var again = Assert.IsType<WritePreview>(ops.UpdateSettings(changes, null).Data);
        ops.UpdateSettings(changes, again.ConfirmToken);
        Assert.Equal("Acme Firm", WorkspaceSettings.Get(ws.Repo, WorkspaceSettings.FirmName));
        Assert.False(WorkspaceSettings.GetBool(ws.Repo, WorkspaceSettings.PurgeEnabled));
        Assert.Contains(ws.Repo.GetAuditLog(), a => a.Action == "settings.update" && a.EntityId == "firm.name");

        var unchanged = ops.UpdateSettings(changes, null);                                           // already applied: no preview
        Assert.IsNotType<WritePreview>(unchanged.Data);
        Assert.Contains("Nothing to change", unchanged.NextSteps![0]);
    }

    [Theory]
    [InlineData("ai.threshold", "7")]
    [InlineData("firm.language", "fr")]
    [InlineData("retention.purge_enabled", "maybe")]
    [InlineData("thread_seq", "1")]
    [InlineData("firm.name", "two\nlines")]
    public void Invalid_or_unknown_settings_are_rejected(string key, string value)
    {
        using var ws = new TempWorkspace();
        var ops = new WorkspaceOperations(ws.Repo, ws.Workspace);
        Assert.Throws<ArgumentException>(() => ops.UpdateSettings(new Dictionary<string, string?> { [key] = value }, null));
    }

    [Fact]
    public void Confirm_tokens_expire()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var tokens = new ConfirmTokens(clock);
        var payload = new { Key = "ai.threshold", To = "2" };
        var t = tokens.Issue("update_settings", payload);
        clock.Now += ConfirmTokens.DefaultLifetime + TimeSpan.FromSeconds(1);
        Assert.Throws<ArgumentException>(() => tokens.Redeem(t, "update_settings", payload));

        var t2 = tokens.Issue("update_settings", payload);
        Assert.Throws<ArgumentException>(() => tokens.Redeem(t2, "other_operation", payload));
    }

    [Fact]
    public void Only_the_latest_previews_are_kept()
    {
        var tokens = new ConfirmTokens();
        var issued = Enumerable.Range(0, ConfirmTokens.MaxPending + 1).Select(i => tokens.Issue("purge_deleted", new { i })).ToList();
        Assert.All(issued, t => Assert.Equal(32, t.Length));
        Assert.Throws<ArgumentException>(() => tokens.Redeem(issued[0], "purge_deleted", new { i = 0 }));
        for (var i = 1; i < issued.Count; i++) tokens.Redeem(issued[i], "purge_deleted", new { i });
    }

    [Fact]
    public void A_cold_tier_policy_blocks_the_purge()
    {
        using var ws = new TempWorkspace();
        ws.Repo.SetSetting(WorkspaceSettings.PurgeEnabled, "false");
        Assert.Throws<InvalidOperationException>(() => new ExportService(ws.Repo, ws.Workspace).PurgeDeleted());
    }

    [Fact]
    public void The_read_only_server_spec_passes_its_flags()
    {
        var spec = McpServerSpec.ForWorkspace(@"C:\Tools\mailvault.exe", @"D:\Work\mail", readOnly: true, toolsets: "setup,curate");
        Assert.Equal(["mcp", "--workspace", @"D:\Work\mail", "--toolsets", "setup,curate", "--read-only"], spec.Args);
        Assert.Equal(["mcp", "--workspace", @"D:\Work\mail"], McpServerSpec.ForWorkspace("x.exe", @"D:\Work\mail").Args);
    }
}
