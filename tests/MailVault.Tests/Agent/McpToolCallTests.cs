using System.Text.Json;
using MailVault.Core.Agent;
using MailVault.Core.Analysis;
using MailVault.Core.Data;
using MailVault.Core.Domain;
using MailVault.Core.Ingestion;
using MailVault.Tests.Analysis;
using ModelContextProtocol;

namespace MailVault.Tests.Agent;

/// <summary>The MCP tool methods themselves (what an AI tool calls), on a sample workspace.</summary>
public class McpToolCallTests
{
    private static readonly DateTime T = new(2024, 3, 1, 2, 0, 0, DateTimeKind.Utc);

    private static async Task<(TempWorkspace Ws, McpContext Ctx)> SeedAsync()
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
                Mail.Msg("1", "Hợp đồng dịch vụ", "ceo@abc.com.vn", "an@acmefirm.com", T, "Gửi hợp đồng đã ký.", "<c1@abc>"),
                Mail.Msg("2", "RE: Hợp đồng dịch vụ", "an@acmefirm.com", "ceo@abc.com.vn", T.AddHours(1), "Cảm ơn anh.", "<c2@f>", "<c1@abc>"),
            ],
        });
        var p = new IngestionPipeline(ws.Repo, ws.Workspace, f);
        await p.IngestAsync([path], null, null, CancellationToken.None);
        p.BuildThreads(null);
        p.Classify(null, CancellationToken.None);
        return (ws, new McpContext(new AgentBridge(ws.Repo), new WorkspaceOperations(ws.Repo, ws.Workspace), new JobManager(ws.Workspace), f, null));
    }

    private static ThreadAnalysis Analysis(string prompt, Func<long, int> score) =>
        JsonSerializer.Deserialize<ThreadAnalysis>(FakeAgent.Analysis(prompt, score))!;

    [Fact]
    public async Task A_scoring_round_through_the_tools()
    {
        var (ws, ctx) = await SeedAsync();
        using (ws)
        {
            var tools = new MailVaultTools(ctx);
            var claim = tools.ClaimThreads();
            Assert.Contains("Hợp đồng dịch vụ", claim);
            var threadId = ws.Repo.QueryThreads().Single().Id;

            // An email of another thread: nothing is saved, and the answer says so instead of failing the call.
            var wrong = tools.SubmitAnalysis(threadId, Analysis("=== EmailId: 999 ===", _ => 4));
            Assert.Contains("ERROR", wrong);
            Assert.Equal(0, ws.Repo.GetStats().ThreadsAnalyzed);

            tools.SubmitAnalysis(threadId, Analysis(claim, id => id == 1 ? 5 : 1));
            var stats = ws.Repo.GetStats();
            Assert.Equal((1L, 1L, 1L), (stats.ThreadsAnalyzed, stats.Keep, stats.Delete));

            using var progress = JsonDocument.Parse(tools.GetProgress());
            Assert.Equal(JsonValueKind.Object, progress.RootElement.ValueKind);
            Assert.Contains("ceo@abc.com.vn", tools.GetThread(threadId));
            Assert.Contains("RE: Hợp đồng dịch vụ", tools.SearchEmails(text: "cảm ơn"));
        }
    }

    [Fact]
    public async Task Bad_input_becomes_a_message_the_agent_can_read()
    {
        var (ws, ctx) = await SeedAsync();
        using (ws)
        {
            var tools = new MailVaultTools(ctx);
            Assert.Contains("999", Assert.Throws<McpException>(() => tools.GetThread(999)).Message);
            Assert.Throws<McpException>(() => tools.SearchEmails(from: "01/02/2024"));
            Assert.Throws<McpException>(() => tools.SearchThreads(group: "NOPE"));
        }
    }
}

public class PerfCommandTests
{
    private static Cli Args(params string[] a) => Cli.Parse(["perf", .. a]);

    [Fact]
    public void Measures_a_workspace_without_writing_to_it()
    {
        using var ws = new TempWorkspace();
        ws.Repo.SetSetting("firm.name", "Acme");
        Assert.Equal(0, PerfCommand.Run(Args("--repeat", "1", "--query", "thuế"), ws.Root));
        Assert.Equal(0, PerfCommand.Run(Args("--sql", "SELECT COUNT(*) AS n FROM emails", "--repeat", "1"), ws.Root));
        Assert.ThrowsAny<Exception>(() => PerfCommand.Run(Args("--sql", "DELETE FROM settings"), ws.Root));
        Assert.Equal("Acme", ws.Repo.GetSetting("firm.name"));

        var copy = Path.Combine(ws.Root, "copy.db");
        Assert.Equal(0, PerfCommand.Run(Args("--copy-to", copy), ws.Root));
        Assert.Equal("Acme", new Repository(new StateDatabase(copy, readOnly: true)).GetSetting("firm.name"));
        Assert.Equal(2, PerfCommand.Run(Args("--copy-to", copy), ws.Root));     // never over an existing file
    }

    [Fact]
    public void A_folder_without_a_database_is_left_alone()
    {
        var folder = Directory.CreateTempSubdirectory("mv-perf").FullName;
        try
        {
            Assert.Equal(2, PerfCommand.Run(Args(), folder));
            Assert.Empty(Directory.EnumerateFileSystemEntries(folder));
        }
        finally { Directory.Delete(folder, true); }
    }
}
