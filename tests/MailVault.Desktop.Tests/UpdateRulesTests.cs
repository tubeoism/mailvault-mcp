using MailVault.Desktop.Services;

namespace MailVault.Desktop.Tests;

public sealed class UpdateRulesTests
{
    [Theory]
    [InlineData(UpdateChannel.Stable, false)]
    [InlineData(UpdateChannel.Beta, true)]
    public void Beta_takes_prereleases(UpdateChannel channel, bool prerelease) =>
        Assert.Equal(prerelease, UpdateRules.IncludePrerelease(channel));

    [Theory]
    [InlineData(UpdateMode.Auto, false, true)]
    [InlineData(UpdateMode.NotifyOnly, false, true)]
    [InlineData(UpdateMode.Off, false, false)]
    [InlineData(UpdateMode.Off, true, true)]
    public void Checks_unless_off_or_when_asked(UpdateMode mode, bool asked, bool check) =>
        Assert.Equal(check, UpdateRules.ShouldCheck(mode, asked));

    [Theory]
    [InlineData(UpdateMode.Auto, false, true)]
    [InlineData(UpdateMode.NotifyOnly, false, false)]
    [InlineData(UpdateMode.NotifyOnly, true, true)]
    [InlineData(UpdateMode.Off, true, true)]
    public void Downloads_alone_only_in_auto(UpdateMode mode, bool asked, bool download) =>
        Assert.Equal(download, UpdateRules.ShouldDownload(mode, asked));

    [Theory]
    [InlineData(UpdateMode.Auto, false, false, true)]
    [InlineData(UpdateMode.Auto, false, true, false)]
    [InlineData(UpdateMode.Auto, true, true, false)]
    [InlineData(UpdateMode.NotifyOnly, false, false, false)]
    [InlineData(UpdateMode.NotifyOnly, true, false, true)]
    [InlineData(UpdateMode.Off, true, false, true)]
    public void Never_installs_under_a_running_mcp_server(UpdateMode mode, bool restart, bool mcp, bool apply) =>
        Assert.Equal(apply, UpdateRules.MayApplyOnExit(mode, restart, mcp));

    [Theory]
    [InlineData(false, "1.0.0", "1.0.0", VersionState.NotUpdatable)]
    [InlineData(true, null, null, VersionState.Latest)]
    [InlineData(true, "1.0.0", null, VersionState.Available)]
    [InlineData(true, "1.0.0", "1.0.0", VersionState.Ready)]
    public void Version_button_state(bool updatable, string? available, string? ready, VersionState state) =>
        Assert.Equal(state, UpdateRules.StateOf(updatable, available, ready));

    [Theory]
    [InlineData("1.2.0", UpdateChannel.Beta, UpdateChannel.Beta, true)]
    [InlineData("1.2.0", UpdateChannel.Beta, UpdateChannel.Stable, false)]      // back to Stable: the Beta package stays unused
    [InlineData("1.2.0", UpdateChannel.Stable, UpdateChannel.Beta, false)]      // Beta may have a newer one: ask it
    [InlineData("1.1.0", UpdateChannel.Stable, UpdateChannel.Stable, false)]    // another package than the recorded one
    [InlineData(null, null, UpdateChannel.Stable, false)]                       // downloaded by an earlier version of the app
    public void A_package_on_disk_is_used_only_on_the_channel_it_came_from(string? recorded, UpdateChannel? from, UpdateChannel now, bool used) =>
        Assert.Equal(used, UpdateRules.IsFromChannel("1.2.0", recorded, from, now));

    [Theory]
    [InlineData(null, null, false)]
    [InlineData("1.1.0", null, true)]
    [InlineData("1.1.0", "1.1.0", false)]
    [InlineData("1.2.0", "1.1.0", true)]
    public void Banner_shows_until_that_version_is_hidden(string? ready, string? dismissed, bool visible) =>
        Assert.Equal(visible, UpdateRules.BannerVisible(ready, dismissed));

    [Theory]
    [InlineData("0.11.0", "0.11.0")]
    [InlineData("0.11.0-dev.3+a1b2c3d", "0.11.0-dev.3")]
    public void Short_version_drops_the_commit(string version, string shortVersion) =>
        Assert.Equal(shortVersion, UpdateRules.ShortVersion(version));

    [Theory]
    [InlineData(@"C:\Users\a\AppData\Local\MailVaultMCP\current\mailvault-mcp.exe", @"C:\Users\a\AppData\Local\MailVaultMCP", true)]
    [InlineData(@"c:\users\a\appdata\local\mailvaultmcp\current\mailvault-mcp.exe", @"C:\Users\a\AppData\Local\MailVaultMCP\", true)]
    [InlineData(@"C:\Users\a\AppData\Local\MailVaultMCP2\current\mailvault-mcp.exe", @"C:\Users\a\AppData\Local\MailVaultMCP", false)]
    [InlineData(@"C:\Program Files\Mail Vault MCP\mailvault-mcp.exe", @"C:\Users\a\AppData\Local\MailVaultMCP", false)]
    [InlineData("", @"C:\x", false)]
    public void Install_folder_match_is_by_whole_folder(string path, string root, bool under) =>
        Assert.Equal(under, UpdateRules.IsUnder(path, root));
}

public sealed class PathListTests
{
    [Theory]
    [InlineData("", @"C:\App", @"C:\App")]
    [InlineData(@"C:\A", @"C:\App", @"C:\A;C:\App")]
    [InlineData(@"C:\A;", @"C:\App", @"C:\A;C:\App")]
    [InlineData(@"C:\A;c:\app\", @"C:\App", @"C:\A;c:\app\")]
    public void Add_is_idempotent(string paths, string dir, string expected) => Assert.Equal(expected, PathList.Add(paths, dir));

    [Theory]
    [InlineData(@"C:\A;C:\App;C:\B", @"C:\App", @"C:\A;C:\B")]
    [InlineData(@"C:\A;c:\app\", @"C:\App", @"C:\A")]
    [InlineData(@"C:\A;C:\Apps", @"C:\App", @"C:\A;C:\Apps")]
    public void Remove_takes_only_that_folder(string paths, string dir, string expected) => Assert.Equal(expected, PathList.Remove(paths, dir));
}
