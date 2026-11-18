using System.Text.Json.Nodes;
using MailVault.Core.Agent;

namespace MailVault.Tests.Agent;

public sealed class McpClientInstallerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mailvault-mcp-tests", Guid.NewGuid().ToString("N"));
    private string AppData => Path.Combine(_root, "Roaming");
    private string Local => Path.Combine(_root, "Local");
    private string Home => Path.Combine(_root, "home");

    private static readonly McpServerSpec Spec = McpServerSpec.ForWorkspace(@"C:\Tools\Mail Vault\mailvault.exe", @"D:\Work\mail");

    public McpClientInstallerTests()
    {
        Directory.CreateDirectory(AppData); Directory.CreateDirectory(Local); Directory.CreateDirectory(Home);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private McpClientInstaller Installer(string? cli = null, Func<string, IReadOnlyList<string>, (int, string)>? run = null) =>
        new(new McpClientPaths(AppData, Local, Home, cli), run);

    [Fact]
    public void Clients_that_are_not_installed_are_reported_and_skipped()
    {
        var status = Installer().Inspect(Spec);
        Assert.All(status, s => Assert.Equal(McpInstallState.NotDetected, s.State));
        Assert.Empty(Installer().InstallAll(Spec));
    }

    [Fact]
    public void Claude_desktop_entry_is_added_next_to_other_servers_and_settings_and_msix_copy_is_kept_in_step()
    {
        var classic = Path.Combine(AppData, "Claude", "claude_desktop_config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(classic)!);
        File.WriteAllText(classic, """
            {
              // user comment
              "mcpServers": { "other": { "command": "x.exe", "args": [] } },
              "globalShortcut": "Ctrl+Space",
            }
            """);
        Directory.CreateDirectory(Path.Combine(Local, "Packages", "Claude_abc123", "LocalCache", "Roaming", "Claude"));

        var r = Installer().Install(McpClientKind.ClaudeDesktop, Spec);
        Assert.True(r.Changed);
        Assert.Equal(2, r.Written.Count);
        Assert.Single(r.Backups);                                       // only the existing file is backed up

        var json = JsonNode.Parse(File.ReadAllText(classic))!;
        Assert.Equal("Ctrl+Space", json["globalShortcut"]!.GetValue<string>());
        Assert.NotNull(json["mcpServers"]!["other"]);
        Assert.Equal(@"C:\Tools\Mail Vault\mailvault.exe", json["mcpServers"]!["mailvault"]!["command"]!.GetValue<string>());
        Assert.Equal(McpInstallState.UpToDate, Installer().Inspect(McpClientKind.ClaudeDesktop, Spec).State);
    }

    [Fact]
    public void Claude_desktop_data_folder_is_used_and_folders_whose_data_moved_are_skipped()
    {
        var data = Path.Combine(Local, "Claude-Data", "claude_abc123");
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "claude_desktop_config.json"), """{ "mcpServers": {}, "preferences": { "x": true } }""");
        foreach (var old in new[] { Path.Combine(AppData, "Claude"), Path.Combine(Local, "Packages", "Claude_abc123", "LocalCache", "Roaming", "Claude") })
        {
            Directory.CreateDirectory(old);
            File.WriteAllText(Path.Combine(old, ".user-data-left.claude_abc123"), "");
        }

        var files = Installer().ConfigFiles(McpClientKind.ClaudeDesktop);
        Assert.Equal([Path.Combine(data, "claude_desktop_config.json")], files);
        var r = Installer().Install(McpClientKind.ClaudeDesktop, Spec);
        Assert.True(r.Changed);
        var json = JsonNode.Parse(File.ReadAllText(files[0]))!;
        Assert.True(json["preferences"]!["x"]!.GetValue<bool>());
        Assert.NotNull(json["mcpServers"]!["mailvault"]);
        Assert.False(File.Exists(Path.Combine(AppData, "Claude", "claude_desktop_config.json")));
    }

    [Fact]
    public void An_identical_entry_is_not_rewritten_and_a_different_one_is_replaced()
    {
        var file = Path.Combine(Home, ".gemini", "config", "mcp_config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "");                                     // Antigravity creates an empty file

        Assert.True(Installer().Install(McpClientKind.Antigravity, Spec).Changed);
        var stamp = File.GetLastWriteTimeUtc(file);
        var again = Installer().Install(McpClientKind.Antigravity, Spec);
        Assert.False(again.Changed);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(file));

        var moved = McpServerSpec.ForWorkspace(@"C:\Tools\Mail Vault\mailvault.exe", @"E:\Other");
        Assert.Equal(McpInstallState.Outdated, Installer().Inspect(McpClientKind.Antigravity, moved).State);
        var r = Installer().Install(McpClientKind.Antigravity, moved);
        Assert.True(r.Changed);
        Assert.Single(r.Backups);
        Assert.Equal(@"E:\Other", JsonNode.Parse(File.ReadAllText(file))!["mcpServers"]!["mailvault"]!["args"]![2]!.GetValue<string>());
    }

    [Fact]
    public void Invalid_json_is_never_overwritten()
    {
        var file = Path.Combine(AppData, "Claude", "claude_desktop_config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "{ not json");
        var r = Installer().Install(McpClientKind.ClaudeDesktop, Spec);
        Assert.Equal(McpInstallState.Error, r.State);
        Assert.Equal("{ not json", File.ReadAllText(file));
    }

    [Fact]
    public void Claude_code_uses_its_cli_and_only_when_needed()
    {
        var calls = new List<string>();
        (int, string) Run(string exe, IReadOnlyList<string> args) { calls.Add(string.Join(' ', args.Take(3))); return (0, ""); }
        var cli = Path.Combine(Home, "claude.exe");

        Installer(cli, Run).Install(McpClientKind.ClaudeCode, Spec);
        Assert.Equal(["mcp add-json mailvault"], calls);

        // Already registered with the same command/args: nothing to run.
        File.WriteAllText(Path.Combine(Home, ".claude.json"),
            new JsonObject { ["mcpServers"] = new JsonObject { ["mailvault"] = Spec.ToJson(withType: true) } }.ToJsonString());
        calls.Clear();
        Assert.False(Installer(cli, Run).Install(McpClientKind.ClaudeCode, Spec).Changed);
        Assert.Empty(calls);

        // Registered differently: removed, then added again.
        Installer(cli, Run).Install(McpClientKind.ClaudeCode, McpServerSpec.ForWorkspace(@"C:\Other\mailvault.exe", @"D:\Work\mail"));
        Assert.Equal(["mcp remove mailvault", "mcp add-json mailvault"], calls);
    }
}
