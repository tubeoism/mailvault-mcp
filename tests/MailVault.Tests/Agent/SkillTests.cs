using System.IO.Compression;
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
}
