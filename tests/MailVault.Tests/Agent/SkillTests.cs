using System.IO.Compression;
using System.Text.Json.Nodes;
using MailVault.Core.Agent;

namespace MailVault.Tests.Agent;

public sealed class SkillTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "mailvault-skill-tests", Guid.NewGuid().ToString("N"));

    public SkillTests() => Directory.CreateDirectory(_home);

    public void Dispose()
    {
        try { Directory.Delete(_home, true); } catch (IOException) { }
    }

    [Fact]
    public void The_shipped_skills_are_embedded_with_their_front_matter_and_references()
    {
        var names = SkillCatalog.All.Select(s => s.Name).ToList();
        Assert.Contains("mailvault-onboarding", names);
        Assert.Contains("mailvault-curate", names);
        Assert.All(SkillCatalog.All, s =>
        {
            Assert.StartsWith(SkillInstaller.NamePrefix, s.Name);
            Assert.True(s.Description.Length is > 40 and < 1024, s.Name);
            Assert.DoesNotContain("---\nname:", s.Body);
            Assert.Contains("get_setup_status", s.Body);
        });
        var onboarding = SkillCatalog.Find("MAILVAULT-ONBOARDING")!;
        Assert.Contains("references/engagements.md", onboarding.Files.Keys);
        Assert.Contains("references/engagements.md", onboarding.FullText());
    }

    [Fact]
    public void Front_matter_is_parsed_and_stripped()
    {
        const string text = "---\nname: mailvault-x\ndescription: Does x: and y\n---\n\n# Title\nBody";
        Assert.Equal("Does x: and y", SkillCatalog.ParseFrontMatter(text)["description"]);
        Assert.Equal("# Title\nBody", SkillCatalog.StripFrontMatter(text));
        Assert.Equal("no front matter", SkillCatalog.StripFrontMatter("no front matter"));
    }

    [Fact]
    public void Claude_code_install_is_skipped_without_claude_code()
    {
        var installer = new SkillInstaller(_home);
        Assert.All(installer.Inspect(), s => Assert.Equal(McpInstallState.NotDetected, s.State));
        Assert.NotNull(installer.InstallClaudeCode().Error);
        Assert.False(Directory.Exists(installer.SkillsRoot));
    }

    [Fact]
    public void Claude_code_install_writes_once_backs_up_changes_and_leaves_other_skills_alone()
    {
        var installer = new SkillInstaller(_home);
        Directory.CreateDirectory(installer.ClaudeDir);
        var other = Path.Combine(installer.SkillsRoot, "someone-else", "SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(other)!);
        File.WriteAllText(other, "keep me");

        var first = installer.InstallClaudeCode();
        Assert.Null(first.Error);
        Assert.Equal(SkillCatalog.All.Count, first.Written.Count);
        Assert.Equal(McpInstallState.UpToDate, installer.OverallState());

        var second = installer.InstallClaudeCode();
        Assert.False(second.Changed);                      // identical: nothing rewritten

        var main = Path.Combine(installer.SkillsRoot, "mailvault-curate", "SKILL.md");
        File.WriteAllText(main, "edited by hand");
        File.WriteAllText(Path.Combine(installer.SkillsRoot, "mailvault-curate", "stale.md"), "old file");
        Assert.Equal(McpInstallState.Outdated, installer.Inspect().Single(s => s.Name == "mailvault-curate").State);

        var third = installer.InstallClaudeCode();
        var backup = Assert.Single(third.Backups);
        Assert.Equal("edited by hand", File.ReadAllText(Path.Combine(backup, "SKILL.md")));
        Assert.False(File.Exists(Path.Combine(installer.SkillsRoot, "mailvault-curate", "stale.md")));
        Assert.Equal(McpInstallState.UpToDate, installer.OverallState());
        Assert.Equal("keep me", File.ReadAllText(other));
    }

    [Fact]
    public void Desktop_packages_hold_the_skill_folder()
    {
        var folder = Path.Combine(_home, "packages");
        var zips = new SkillInstaller(_home).ExportPackages(folder);
        Assert.Equal(SkillCatalog.All.Count, zips.Count);
        using var zip = ZipFile.OpenRead(Path.Combine(folder, "mailvault-onboarding.zip"));
        Assert.Contains(zip.Entries, e => e.FullName == "mailvault-onboarding/SKILL.md");
        Assert.Contains(zip.Entries, e => e.FullName == "mailvault-onboarding/references/engagements.md");
    }

    private static readonly McpServerSpec Server = McpServerSpec.ForWorkspace(@"C:\Program Files\Mail Vault\mailvault-mcp.exe", @"D:\Work\vault");

    private static JsonObject ReadJson(string path) => JsonNode.Parse(File.ReadAllText(path))!.AsObject();

    private static string Text(string path) => File.ReadAllText(path).Replace("\r\n", "\n");

    [Fact]
    public void Plugin_has_the_manifest_every_skill_and_the_mcp_server()
    {
        var root = Path.Combine(_home, "market");
        var r = new SkillInstaller(_home).ExportPlugin(root, Server, "1.2.3");
        Assert.Null(r.Error);
        var plugin = Path.Combine(root, "mailvault");
        Assert.Equal(plugin, r.PluginFolder);

        var manifest = ReadJson(Path.Combine(plugin, ".claude-plugin", "plugin.json"));
        Assert.Equal("mailvault", manifest["name"]!.GetValue<string>());
        Assert.Equal("1.2.3", manifest["version"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(manifest["description"]!.GetValue<string>()));
        Assert.Equal("Mail Vault", manifest["author"]!["name"]!.GetValue<string>());

        // every embedded skill, file for file, under skills/<name>/
        Assert.Equal(SkillCatalog.All.Select(s => s.Name).Order(),
            Directory.GetDirectories(Path.Combine(plugin, "skills")).Select(d => Path.GetFileName(d)!).Order());
        Assert.All(SkillCatalog.All, s => Assert.All(s.Files, f =>
            Assert.Equal(f.Value, Text(Path.Combine(plugin, "skills", s.Name, f.Key.Replace('/', Path.DirectorySeparatorChar))))));
        Assert.True(File.Exists(Path.Combine(plugin, "skills", "mailvault-onboarding", "references", "engagements.md")));

        // .mcp.json holds the same entry McpClientInstaller writes
        var servers = ReadJson(Path.Combine(plugin, ".mcp.json"))["mcpServers"]!.AsObject();
        var entry = Assert.Single(servers);
        Assert.Equal(McpServerSpec.DefaultName, entry.Key);
        Assert.True(Server.Matches(entry.Value));
        Assert.Equal(["mcp", "--workspace", @"D:\Work\vault"], entry.Value!["args"]!.AsArray().Select(a => a!.GetValue<string>()));

        // marketplace.json lists the plugin with a ./ relative source
        var market = ReadJson(Path.Combine(root, ".claude-plugin", "marketplace.json"));
        Assert.Equal(SkillPlugin.MarketplaceName, market["name"]!.GetValue<string>());
        Assert.NotNull(market["owner"]!["name"]);
        var listed = Assert.Single(market["plugins"]!.AsArray())!;
        Assert.Equal("mailvault", listed["name"]!.GetValue<string>());
        Assert.Equal("./mailvault", listed["source"]!.GetValue<string>());
        Assert.Equal("1.2.3", listed["version"]!.GetValue<string>());
        Assert.Contains("claude plugin install mailvault@mailvault-local", r.InstallCommands);
    }

    [Fact]
    public void Plugin_zip_is_the_plugin_folder_in_the_layout_the_desktop_upload_accepts()
    {
        var root = Path.Combine(_home, "market");
        var installer = new SkillInstaller(_home);
        var r = installer.ExportPlugin(root, Server, "1.2.3");
        Assert.Null(r.Error);
        Assert.Equal(Path.Combine(root, "mailvault.zip"), r.ZipPath);

        using (var zip = System.IO.Compression.ZipFile.OpenRead(r.ZipPath!))
        {
            var names = zip.Entries.Select(e => e.FullName).ToList();
            // one top-level folder holding the manifest at .claude-plugin/plugin.json, and no top-level bin/
            Assert.All(names, n => Assert.StartsWith("mailvault/", n));
            Assert.Single(names, n => n.EndsWith(".claude-plugin/plugin.json", StringComparison.Ordinal));
            Assert.Contains("mailvault/.claude-plugin/plugin.json", names);
            Assert.DoesNotContain(names, n => n.StartsWith("mailvault/bin/", StringComparison.Ordinal));
            Assert.Contains("mailvault/.mcp.json", names);
            // same files as the plugin folder, byte for byte
            var folderFiles = Directory.GetFiles(r.PluginFolder, "*", SearchOption.AllDirectories)
                .Select(f => "mailvault/" + Path.GetRelativePath(r.PluginFolder, f).Replace('\\', '/')).Order();
            Assert.Equal(folderFiles, names.Order());
            foreach (var e in zip.Entries)
            {
                using var s = new StreamReader(e.Open());
                Assert.Equal(Text(Path.Combine(root, e.FullName.Replace('/', Path.DirectorySeparatorChar))), s.ReadToEnd());
            }
        }
        Assert.False(installer.ExportPlugin(root, Server, "1.2.3").Changed);              // same plugin, same zip bytes
        Assert.Contains(r.ZipPath!, installer.ExportPlugin(root, Server, "1.2.4").Written);
    }

    [Fact]
    public void Plugin_without_a_server_has_no_mcp_json()
    {
        var root = Path.Combine(_home, "market");
        var r = new SkillInstaller(_home).ExportPlugin(root, null, "1.0.0");
        Assert.Null(r.Error);
        Assert.False(File.Exists(Path.Combine(root, "mailvault", ".mcp.json")));
        Assert.True(File.Exists(Path.Combine(root, "mailvault", "skills", "mailvault-start", "SKILL.md")));
    }

    [Fact]
    public void Plugin_export_keeps_other_entries_and_files_and_rewrites_only_its_own()
    {
        var root = Path.Combine(_home, "market");
        Directory.CreateDirectory(Path.Combine(root, ".claude-plugin"));
        File.WriteAllText(Path.Combine(root, ".claude-plugin", "marketplace.json"), """
            {
              // a marketplace with other plugins
              "name": "team-tools",
              "owner": { "name": "Tran Van An" },
              "plugins": [
                { "name": "formatter", "source": "./formatter" },
                { "name": "mailvault", "source": "./old", "version": "0.0.1" }
              ]
            }
            """);
        var neighbour = Path.Combine(root, "formatter", "README.md");
        Directory.CreateDirectory(Path.GetDirectoryName(neighbour)!);
        File.WriteAllText(neighbour, "keep me");

        var installer = new SkillInstaller(_home);
        Assert.Null(installer.ExportPlugin(root, Server, "2.0.0").Error);
        var market = ReadJson(Path.Combine(root, ".claude-plugin", "marketplace.json"));
        Assert.Equal("team-tools", market["name"]!.GetValue<string>());
        Assert.Equal("Tran Van An", market["owner"]!["name"]!.GetValue<string>());
        var plugins = market["plugins"]!.AsArray();
        Assert.Equal(2, plugins.Count);
        Assert.Equal("./formatter", plugins.Single(p => p!["name"]!.GetValue<string>() == "formatter")!["source"]!.GetValue<string>());
        Assert.Equal("./mailvault", plugins.Single(p => p!["name"]!.GetValue<string>() == "mailvault")!["source"]!.GetValue<string>());
        Assert.Equal("keep me", File.ReadAllText(neighbour));

        Assert.False(installer.ExportPlugin(root, Server, "2.0.0").Changed);   // identical: nothing rewritten

        // a stale file inside the plugin is removed, an edited one restored
        var curate = Path.Combine(root, "mailvault", "skills", "mailvault-curate");
        File.WriteAllText(Path.Combine(curate, "stale.md"), "old");
        File.WriteAllText(Path.Combine(curate, "SKILL.md"), "edited");
        Assert.True(installer.ExportPlugin(root, Server, "2.0.0").Changed);
        Assert.False(File.Exists(Path.Combine(curate, "stale.md")));
        Assert.Equal(SkillCatalog.Find("mailvault-curate")!.Files["SKILL.md"], Text(Path.Combine(curate, "SKILL.md")));
        Assert.Equal("keep me", File.ReadAllText(neighbour));
    }

    [Fact]
    public void Plugin_export_never_overwrites_a_broken_marketplace_or_a_foreign_folder()
    {
        var root = Path.Combine(_home, "broken");
        Directory.CreateDirectory(Path.Combine(root, ".claude-plugin"));
        var file = Path.Combine(root, ".claude-plugin", "marketplace.json");
        File.WriteAllText(file, "{ not json");
        var r = new SkillInstaller(_home).ExportPlugin(root, Server, "1.0.0");
        Assert.NotNull(r.Error);
        Assert.Equal("{ not json", File.ReadAllText(file));
        Assert.False(Directory.Exists(Path.Combine(root, "mailvault")));

        var foreignFile = Path.Combine(_home, "foreign", "mailvault", "notes.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(foreignFile)!);
        File.WriteAllText(foreignFile, "not a plugin");
        Assert.NotNull(new SkillInstaller(_home).ExportPlugin(Path.Combine(_home, "foreign"), Server, "1.0.0").Error);
        Assert.Equal("not a plugin", File.ReadAllText(foreignFile));
    }

    [Fact]
    public void Plugin_version_is_the_product_version_without_build_metadata()
    {
        var v = SkillPlugin.CurrentVersion();
        Assert.Matches(@"^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$", v);
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "VERSION")) && File.Exists(Path.Combine(dir.FullName, "MailVault.slnx")))
            {
                Assert.StartsWith(File.ReadAllText(Path.Combine(dir.FullName, "VERSION")).Trim(), v);
                break;
            }
    }
}
