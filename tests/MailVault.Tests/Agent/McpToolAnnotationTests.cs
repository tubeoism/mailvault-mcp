using MailVault.Core.Agent;
using MailVault.Core.Analysis;
using MailVault.Core.Ingestion;

namespace MailVault.Tests.Agent;

/// <summary>
/// Every MCP tool tells the AI tool what it does. Missing hints count as "destructive, open world" in the MCP spec, which
/// made auto-mode permission checks refuse claim_threads in the middle of a scoring run.
/// </summary>
public class McpToolAnnotationTests
{
    /// <summary>The only tools that delete or release something; everything else must not look destructive.</summary>
    private static readonly string[] Destructive =
        ["remove_project", "remove_internal_topic", "remove_retention_rule", "purge_deleted", "remove_service_line", "remove_from_hold", "release_hold", "delete_hold"];

    private static IReadOnlyList<ModelContextProtocol.Server.McpServerTool> AllTools(TempWorkspace ws) =>
        McpCatalog.Tools(new McpContext(new AgentBridge(ws.Repo), new WorkspaceOperations(ws.Repo, ws.Workspace), new JobManager(ws.Workspace),
            new FakeMailSourceFactory(), null), McpCatalog.ParseToolsets(null), readOnly: false);

    [Fact]
    public void Every_tool_has_explicit_hints_and_only_deleting_tools_are_destructive()
    {
        using var ws = new TempWorkspace();
        var tools = AllTools(ws);
        Assert.True(tools.Count > 70);
        Assert.All(tools, t =>
        {
            var a = t.ProtocolTool.Annotations;
            Assert.NotNull(a);
            Assert.False(a!.OpenWorldHint, t.ProtocolTool.Name);
            Assert.NotNull(a.ReadOnlyHint);
            Assert.NotNull(a.DestructiveHint);
            Assert.NotNull(a.IdempotentHint);
            Assert.False(string.IsNullOrWhiteSpace(a.Title), t.ProtocolTool.Name);
        });
        Assert.Equal(Destructive.Order(), tools.Where(t => t.ProtocolTool.Annotations!.DestructiveHint == true).Select(t => t.ProtocolTool.Name).Order());
        var claim = tools.Single(t => t.ProtocolTool.Name == "claim_threads").ProtocolTool.Annotations!;
        Assert.False(claim.DestructiveHint);
        Assert.False(claim.ReadOnlyHint);                                        // it leases threads: never offered read-only
        Assert.Equal("Claim threads", claim.Title);
    }

    [Fact]
    public void Get_job_can_wait_for_the_job_to_end()
    {
        using var ws = new TempWorkspace();
        var jobs = new JobManager(ws.Workspace);
        var jobId = new WorkspaceOperations(ws.Repo, ws.Workspace).StartReclassify(jobs, dryRun: true).Id;
        var info = jobs.Wait(jobId, TimeSpan.FromSeconds(30));
        Assert.NotEqual(JobStatus.Running, info.Status);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Equal(info.Status, jobs.Wait(jobId, TimeSpan.FromSeconds(30), cts.Token).Status);   // returns at once when cancelled
    }
}

/// <summary>
/// The guided skills are how an AI tool learns to use Mail Vault: every MCP tool must be taught by at least one skill
/// (not merely named in the unattended run's "never call" list), so a new tool cannot ship without guidance.
/// </summary>
public class SkillCoverageTests
{
    [Fact]
    public void Every_mcp_tool_is_taught_by_at_least_one_skill()
    {
        using var ws = new TempWorkspace();
        var tools = McpCatalog.Tools(new McpContext(new AgentBridge(ws.Repo), new WorkspaceOperations(ws.Repo, ws.Workspace),
            new JobManager(ws.Workspace), new FakeMailSourceFactory(), null), McpCatalog.ParseToolsets(null), readOnly: false)
            .Select(t => t.ProtocolTool.Name).ToList();
        var taught = string.Join("\n", SkillCatalog.All.Select(s => WithoutNeverCallLists(s.FullText())));
        var missing = tools.Where(t => !System.Text.RegularExpressions.Regex.IsMatch(taught, $@"(?<![a-z_]){t}(?![a-z_])")).ToList();
        Assert.True(missing.Count == 0, "Tools no skill teaches: " + string.Join(", ", missing));
    }

    /// <summary>
    /// Tool arguments are camelCase on the wire (includeCold, threadIds, confirmToken…). A skill or tool description that
    /// writes one as snake_case teaches the AI an argument the server silently ignores (an evidence search then skips
    /// DELETE emails). "service_line(s)" are also a profile kind and a setup step, so they are not checked.
    /// </summary>
    [Fact]
    public void Skills_and_descriptions_name_arguments_as_the_server_expects()
    {
        using var ws = new TempWorkspace();
        var tools = McpCatalog.Tools(new McpContext(new AgentBridge(ws.Repo), new WorkspaceOperations(ws.Repo, ws.Workspace),
            new JobManager(ws.Workspace), new FakeMailSourceFactory(), null), McpCatalog.ParseToolsets(null), readOnly: false)
            .Select(t => t.ProtocolTool).ToList();
        var args = tools.SelectMany(t => t.InputSchema.TryGetProperty("properties", out var props)
                ? props.EnumerateObject().Select(p => p.Name) : []).Distinct()
            .Where(n => n.Any(char.IsUpper)).ToList();
        var text = string.Join('\n', SkillCatalog.All.Select(s => s.FullText()))
                   + string.Join('\n', tools.Select(t => t.Description + " " + t.InputSchema.GetRawText()));
        var wrong = args.Select(n => System.Text.RegularExpressions.Regex.Replace(n, "([A-Z])", m => "_" + char.ToLowerInvariant(m.Value[0])))
            .Where(s => s is not ("service_line" or "service_lines") && System.Text.RegularExpressions.Regex.IsMatch(text, $@"(?<![\w.]){s}(?![\w])"))
            .ToList();
        Assert.True(wrong.Count == 0, "snake_case argument names (use camelCase): " + string.Join(", ", wrong));
    }

    /// <summary>Drops "Không bao giờ gọi: …" paragraphs: naming a tool there forbids it, it does not teach it.</summary>
    private static string WithoutNeverCallLists(string text) =>
        System.Text.RegularExpressions.Regex.Replace(text, @"Không bao giờ gọi:[\s\S]*?(\n\s*\n|```)", "");
}
