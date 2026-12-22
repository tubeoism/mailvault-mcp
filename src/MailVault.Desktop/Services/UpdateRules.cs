namespace MailVault.Desktop.Services;

/// <summary>Where updates come from: releases marked as final only, or pre-releases (Beta) too.</summary>
public enum UpdateChannel { Stable, Beta }

/// <summary>
/// What the app does when a new version is out: download it in the background and install it when the app is closed
/// (default), only show that it exists, or never check.
/// </summary>
public enum UpdateMode { Auto, NotifyOnly, Off }

/// <summary>State of the version button in the top bar.</summary>
public enum VersionState
{
    /// <summary>Not an installed copy (run from source, a build folder or a portable copy): never updates itself.</summary>
    NotUpdatable,
    /// <summary>The last check found nothing newer (or no check has run yet).</summary>
    Latest,
    /// <summary>A newer version exists and is not downloaded yet.</summary>
    Available,
    /// <summary>A newer version is downloaded: it is installed when the app closes or on "Restart to update".</summary>
    Ready,
}

/// <summary>The rules of self-update, kept free of WPF and Velopack so they can be tested.</summary>
public static class UpdateRules
{
    public static readonly TimeSpan FirstCheck = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    /// <summary>Beta also takes GitHub releases marked as pre-release; Stable only final releases.</summary>
    public static bool IncludePrerelease(UpdateChannel channel) => channel == UpdateChannel.Beta;

    /// <summary>
    /// Whether the package Velopack finds on disk may be installed: only when it is the one recorded as downloaded from the
    /// channel in use. Any other (another channel, or not recorded) is ignored and the channel is asked again — which finds the
    /// same package without downloading it twice when it does belong to the channel.
    /// </summary>
    public static bool IsFromChannel(string packageVersion, string? recordedVersion, UpdateChannel? recordedChannel, UpdateChannel channel) =>
        recordedChannel == channel && string.Equals(packageVersion, recordedVersion, StringComparison.OrdinalIgnoreCase);

    /// <summary>Checks on a timer except when updates are off; a check the user asks for always runs.</summary>
    public static bool ShouldCheck(UpdateMode mode, bool userAsked) => userAsked || mode != UpdateMode.Off;

    /// <summary>Downloads on its own only in <see cref="UpdateMode.Auto"/>; a check the user asks for downloads too.</summary>
    public static bool ShouldDownload(UpdateMode mode, bool userAsked) => userAsked || mode == UpdateMode.Auto;

    /// <summary>
    /// Whether a downloaded version may be installed when the app exits. Never while the Mail Vault MCP server (started by
    /// Claude Desktop / Claude Code from the install folder) is running: its files would be replaced under it. Otherwise
    /// when the user asked for it ("Restart to update"), or on any exit in <see cref="UpdateMode.Auto"/>.
    /// </summary>
    public static bool MayApplyOnExit(UpdateMode mode, bool restartRequested, bool mcpServerRunning) =>
        !mcpServerRunning && (restartRequested || mode == UpdateMode.Auto);

    public static VersionState StateOf(bool updatable, string? availableVersion, string? readyVersion) =>
        !updatable ? VersionState.NotUpdatable
        : !string.IsNullOrEmpty(readyVersion) ? VersionState.Ready
        : !string.IsNullOrEmpty(availableVersion) ? VersionState.Available
        : VersionState.Latest;

    /// <summary>The banner shows a downloaded version until the user hides that version (hiding one does not hide a newer one).</summary>
    public static bool BannerVisible(string? readyVersion, string? dismissedVersion) =>
        !string.IsNullOrEmpty(readyVersion) && !string.Equals(readyVersion, dismissedVersion, StringComparison.OrdinalIgnoreCase);

    /// <summary>"0.11.0-dev.3+a1b2c3d" → "0.11.0-dev.3": the commit hash only lengthens the button.</summary>
    public static string ShortVersion(string version)
    {
        var plus = version.IndexOf('+');
        return plus < 0 ? version : version[..plus];
    }

    /// <summary>True when <paramref name="path"/> is inside <paramref name="root"/> (case-insensitive, whole folder names).</summary>
    public static bool IsUnder(string path, string root)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(root)) return false;
        var r = root.TrimEnd('\\', '/') + "\\";
        return path.Replace('/', '\\').StartsWith(r.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase);
    }
}
