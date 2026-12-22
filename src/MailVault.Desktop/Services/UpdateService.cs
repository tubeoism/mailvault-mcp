using System.Diagnostics;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailVault.Desktop.ViewModels;
using Velopack;
using Velopack.Sources;

namespace MailVault.Desktop.Services;

public sealed record UpdateChannelOption(UpdateChannel Value, string Label);
public sealed record UpdateModeOption(UpdateMode Value, string Label);

/// <summary>Result of one check for a new version.</summary>
public enum UpdateCheckResult { NotInstalled, Latest, Available, Ready, Busy, Failed }

/// <summary>
/// Self-update with Velopack from the GitHub releases of the public repository (<see cref="RepoUrl"/>): Stable takes final
/// releases only, Beta pre-releases too. Checks 60 seconds after start and then every 6 hours (<see cref="UpdateRules"/>),
/// downloads in the background (a delta package when possible), and installs when the app is closed or when the user
/// presses "Restart to update" — never while the Mail Vault MCP server runs from the install folder, and never to an older
/// version. Only version information and packages are fetched; nothing about the workspace is sent. Failures are logged
/// and shown in Settings, never as an error dialog.
/// </summary>
public sealed partial class UpdateService : ObservableObject, IDisposable
{
    public const string RepoUrl = "https://github.com/tubeoism/mailvault-mcp";
    public const string McpExeName = "mailvault-mcp";

    private readonly AppSettings _settings;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Timer? _timer;
    private VelopackAsset? _pending;
    private bool _restartAfterApply, _suppressApply;

    public UpdateService(AppSettings settings)
    {
        _settings = settings;
        SelectedChannel = Channels.FirstOrDefault(c => c.Value == settings.UpdateChannel) ?? Channels[0];
        SelectedMode = Modes.FirstOrDefault(m => m.Value == settings.UpdateMode) ?? Modes[0];
        IsInstalled = DetectInstalled();
        StatusText = IsInstalled ? "" : Loc.T("Update.NotInstalled");
    }

    public IReadOnlyList<UpdateChannelOption> Channels { get; } =
        [new(UpdateChannel.Stable, Loc.T("Update.Channel.Stable")), new(UpdateChannel.Beta, Loc.T("Update.Channel.Beta"))];

    public IReadOnlyList<UpdateModeOption> Modes { get; } =
        [new(UpdateMode.Auto, Loc.T("Update.Mode.Auto")), new(UpdateMode.NotifyOnly, Loc.T("Update.Mode.NotifyOnly")), new(UpdateMode.Off, Loc.T("Update.Mode.Off"))];

    [ObservableProperty] public partial UpdateChannelOption SelectedChannel { get; set; }
    [ObservableProperty] public partial UpdateModeOption SelectedMode { get; set; }

    /// <summary>Installed by the Velopack setup (not run from source or a build folder): only then can it update itself.</summary>
    public bool IsInstalled { get; }

    /// <summary>Newer version seen on the channel (downloading, failed or downloaded); null when the last check found none.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(State), nameof(VersionToolTip))]
    public partial string? AvailableVersion { get; private set; }

    /// <summary>Downloaded version waiting for a restart; null when none.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(State), nameof(VersionToolTip), nameof(BannerVisible), nameof(BannerText))]
    public partial string? ReadyVersion { get; private set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(BannerVisible))]
    public partial string? DismissedVersion { get; private set; }

    [ObservableProperty] public partial bool IsChecking { get; private set; }
    [ObservableProperty] public partial string StatusText { get; private set; } = "";

    public string CurrentVersion => UpdateRules.ShortVersion(AppInfo.Version);
    public string VersionLabel => "v" + CurrentVersion;
    public VersionState State => UpdateRules.StateOf(IsInstalled, AvailableVersion, ReadyVersion);
    public bool BannerVisible => UpdateRules.BannerVisible(ReadyVersion, DismissedVersion ?? _settings.DismissedUpdateVersion);
    public string BannerText => ReadyVersion is { } v ? Loc.F("Update.Banner", v) : "";

    public string VersionToolTip => State switch
    {
        VersionState.Ready => Loc.F("Update.Tip.Ready", AppInfo.Version, ReadyVersion),
        VersionState.Available => Loc.F("Update.Tip.Available", AppInfo.Version, AvailableVersion),
        VersionState.Latest => Loc.F("Update.Tip.Latest", AppInfo.Version),
        _ => Loc.F("Update.Tip.NotUpdatable", AppInfo.Version),
    };

    /// <summary>A version finished downloading (for the tray notice while the window is hidden).</summary>
    public event Action<string>? Downloaded;

    partial void OnSelectedChannelChanged(UpdateChannelOption value)
    {
        if (value is null || value.Value == _settings.UpdateChannel) return;
        _settings.UpdateChannel = value.Value;
        _settings.Save();
        // Another channel: what was found or downloaded on the old one no longer applies (a Beta build is not installed on Stable).
        _pending = null;
        (AvailableVersion, ReadyVersion) = (null, null);
        StatusText = "";
        if (IsInstalled) _ = CheckAsync(userAsked: false);
    }

    partial void OnSelectedModeChanged(UpdateModeOption value)
    {
        if (value is null || value.Value == _settings.UpdateMode) return;
        _settings.UpdateMode = value.Value;
        _settings.Save();
    }

    private static bool DetectInstalled()
    {
        try { return new UpdateManager(new GithubSource(RepoUrl, null!, false)).IsInstalled; }
        catch (Exception) { return false; }
    }

    private static UpdateManager Manager(UpdateChannel channel) =>
        new(new GithubSource(RepoUrl, null!, UpdateRules.IncludePrerelease(channel)),
            new UpdateOptions { AllowVersionDowngrade = false });

    /// <summary>Starts the timer (first check after a minute, then every six hours). Does nothing for a copy not installed by the setup.</summary>
    public void Start()
    {
        if (!IsInstalled || _timer is not null) return;
        _timer = new Timer(_ => _ = CheckAsync(userAsked: false), null, UpdateRules.FirstCheck, UpdateRules.Interval);
    }

    [RelayCommand]
    private async Task CheckNow()
    {
        var result = await CheckAsync(userAsked: true);
        if (result == UpdateCheckResult.Busy) return;
        OnUi(() => StatusText = result switch
        {
            UpdateCheckResult.NotInstalled => Loc.T("Update.NotInstalled"),
            UpdateCheckResult.Latest => Loc.F("Update.Status.Latest", CurrentVersion),
            UpdateCheckResult.Ready => Loc.F("Update.Status.Ready", ReadyVersion),
            UpdateCheckResult.Available => Loc.F("Update.Status.Available", AvailableVersion),
            _ => Loc.T("Update.Status.Failed"),
        });
    }

    /// <summary>Checks the channel and downloads a newer version when the mode (or the user) allows. Never throws.</summary>
    public async Task<UpdateCheckResult> CheckAsync(bool userAsked)
    {
        if (!IsInstalled) return UpdateCheckResult.NotInstalled;
        if (!UpdateRules.ShouldCheck(_settings.UpdateMode, userAsked)) return UpdateCheckResult.Latest;
        if (!await _gate.WaitAsync(0)) return UpdateCheckResult.Busy;
        OnUi(() => IsChecking = true);
        try
        {
            // The user may switch channels while a check or a download runs: its result is dropped and the new channel asked.
            while (true)
                if (await CheckChannelAsync(_settings.UpdateChannel, userAsked) is { } result) return result;
        }
        catch (Exception ex)
        {
            Log("check failed: " + ex.Message);
            return UpdateCheckResult.Failed;
        }
        finally
        {
            OnUi(() => IsChecking = false);
            _gate.Release();
        }
    }

    /// <summary>One check of <paramref name="channel"/>; null when another channel was chosen meanwhile.</summary>
    private async Task<UpdateCheckResult?> CheckChannelAsync(UpdateChannel channel, bool userAsked)
    {
        var manager = Manager(channel);
        if (manager.UpdatePendingRestart is { } waiting && UpdateRules.IsFromChannel(waiting.Version.ToString(),
                _settings.DownloadedUpdateVersion, _settings.DownloadedUpdateChannel, channel))
        {
            SetReady(waiting, channel, notify: false);
            return UpdateCheckResult.Ready;
        }
        var info = await manager.CheckForUpdatesAsync();
        if (_settings.UpdateChannel != channel) return null;
        var version = info?.TargetFullRelease.Version.ToString();
        OnUi(() => { if (_settings.UpdateChannel == channel) AvailableVersion = version; });
        if (info is null) return UpdateCheckResult.Latest;
        if (!UpdateRules.ShouldDownload(_settings.UpdateMode, userAsked)) return UpdateCheckResult.Available;
        Log($"downloading {version} ({channel})");
        await manager.DownloadUpdatesAsync(info);
        if (_settings.UpdateChannel != channel) return null;
        SetReady(info.TargetFullRelease, channel, notify: true);
        return UpdateCheckResult.Ready;
    }

    private void SetReady(VelopackAsset asset, UpdateChannel channel, bool notify)
    {
        var version = asset.Version.ToString();
        // On the UI thread, where the channel is changed too: a package of the channel just left is never kept.
        OnUi(() =>
        {
            if (_settings.UpdateChannel != channel) return;
            var first = _pending is null || _pending.Version != asset.Version;
            _pending = asset;
            (AvailableVersion, ReadyVersion) = (version, version);
            if (!UpdateRules.IsFromChannel(version, _settings.DownloadedUpdateVersion, _settings.DownloadedUpdateChannel, channel))
            {
                (_settings.DownloadedUpdateVersion, _settings.DownloadedUpdateChannel) = (version, channel);
                try { _settings.Save(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log("settings: " + ex.Message); }
            }
            if (!notify || !first) return;
            Log($"downloaded {version}; installs when the app closes");
            Downloaded?.Invoke(version);
        });
    }

    [RelayCommand]
    private void DismissBanner()
    {
        if (ReadyVersion is not { } v) return;
        _settings.DismissedUpdateVersion = v;
        _settings.Save();
        DismissedVersion = v;
    }

    /// <summary>Velopack's root folder (holds current\ and Update.exe): the MCP server started from it uses the files an update replaces.</summary>
    private static string InstallRoot => Path.GetDirectoryName(AppContext.BaseDirectory.TrimEnd('\\', '/')) ?? AppContext.BaseDirectory;

    /// <summary>True when a Mail Vault MCP server started from this install (by Claude Desktop, Claude Code…) is running.</summary>
    public static bool McpServerRunning()
    {
        var root = InstallRoot;
        foreach (var p in Process.GetProcessesByName(McpExeName))
        {
            using (p)
            {
                try
                {
                    if (p.MainModule?.FileName is { } file && UpdateRules.IsUnder(file, root)) return true;
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    // Another user's process, or one that just ended: not ours to wait for.
                }
            }
        }
        return false;
    }

    /// <summary>The user pressed "Restart to update": install on exit and open the new version.</summary>
    public void RequestRestart() => _restartAfterApply = true;

    /// <summary>The app restarts for another reason (language): do not install now, the next exit will.</summary>
    public void SuppressApplyOnExit() => _suppressApply = true;

    /// <summary>
    /// Called once when the app exits: hands a downloaded version to Velopack's Update.exe, which installs it after this process
    /// ends (silently) and reopens the app if the user asked for a restart. Returns true when handed over.
    /// </summary>
    public bool ApplyOnExit()
    {
        if (_pending is null || _suppressApply) return false;
        try
        {
            if (!UpdateRules.MayApplyOnExit(_settings.UpdateMode, _restartAfterApply, McpServerRunning()))
            {
                Log($"{_pending.Version} not installed on exit (mode {_settings.UpdateMode}, or the MCP server is running)");
                return false;
            }
            Log($"installing {_pending.Version} after exit (reopen: {_restartAfterApply})");
            Manager(_settings.UpdateChannel).WaitExitThenApplyUpdates(_pending, silent: true, restart: _restartAfterApply);
            return true;
        }
        catch (Exception ex)
        {
            Log("could not start the installer: " + ex.Message);
            return false;
        }
    }

    private static void OnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }

    /// <summary>Writes to the workspace log (logs\app_*.log); never throws.</summary>
    private static void Log(string message)
    {
        try { (App.Services?.GetService(typeof(AppState)) as AppState)?.Workspace.Log("update", message); }
        catch (Exception) { /* logging must never break the update */ }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _gate.Dispose();
    }
}
