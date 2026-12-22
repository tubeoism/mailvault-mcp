using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using MaterialDesignThemes.Wpf;
using Microsoft.Extensions.DependencyInjection;
using MailVault.Core;
using MailVault.Desktop.Services;
using MailVault.Desktop.ViewModels;

namespace MailVault.Desktop;

public partial class App : Application
{
    public static IServiceProvider Services { get; private set; } = null!;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Language and culture are set here, before any await: culture changed inside an async method is undone for the
        // UI thread when the method first yields, and every number/date the code formats ("20,138" instead of "20.138")
        // would then follow the Windows culture instead of the app language.
        var settings = AppSettings.Load();
        Loc.Load(settings.Language);
        StartAsync(e, settings);
    }

    private async void StartAsync(StartupEventArgs e, AppSettings settings)
    {
        DispatcherUnhandledException += OnUnhandled;
        Core.Diagnostics.Perf.UiThreadId = Environment.CurrentManagedThreadId;
        Core.Text.TextNormalizer.EnsureCodePages();
        // Until the main window exists, closing the splash must not end the app; afterwards closing the window ends it
        // (Closed → Shutdown) unless the app keeps running in the notification area.
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // One copy per user: starting it again brings the running window back.
        _instance = new SingleInstance();
        if (!_instance.TryClaim())
        {
            Shutdown();
            return;
        }
        var minimized = e.Args.Contains(StartupRegistration.MinimizedArg, StringComparer.OrdinalIgnoreCase);

        var theme = new ThemeService();
        theme.Apply(settings.Theme);

        if (settings.CannotOpen is { } reason)
        {
            MessageBox.Show(Loc.F("Settings.CannotOpen", UserSettingsFile.Current().Path, reason), "Mail Vault MCP", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown();
            return;
        }
        // Damaged settings.json: the user names the workspace again. Opening the default one would look like an empty archive.
        if (settings.WorkspaceLost)
        {
            if (Views.WelcomeWindow.AskAgain(OverviewSnapshot.LastWorkspace()) is not { } folder)
            {
                Shutdown();
                return;
            }
            settings.WorkspaceFolder = folder;
            settings.Save();
        }
        else if (settings.WasDamaged)
        {
            settings.Save();
            _notice = Loc.T("Settings.Damaged");
        }
        // First start on this computer: ask where the workspace should live (default Documents\mailvault-mcp).
        if (settings.IsFirstRun)
        {
            settings.WorkspaceFolder = Views.WelcomeWindow.Ask();
            settings.Save();
        }

        // Opening a large workspace (schema upgrade, statistics) can take a while: never do it on the UI thread.
        var splash = new SplashWindow(Loc.F("App.OpeningWorkspace", settings.WorkspaceFolder));
        if (!minimized) splash.Show();

        AppState state;
        try
        {
            state = await Task.Run(() => { using var _ = Core.Diagnostics.Perf.Measure("startup.open-workspace"); return new AppState(settings); });
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.IO.IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(splash, Loc.F("App.WorkspaceFallback", settings.WorkspaceFolder, ex.Message), "Mail Vault MCP",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            settings.WorkspaceFolder = System.IO.Path.Combine(UserSettingsFile.Current().Folder, "workspace");
            state = await Task.Run(() => { using var _ = Core.Diagnostics.Perf.Measure("startup.open-workspace"); return new AppState(settings); });
        }

        ConfigurePerf(state);
        state.WorkspaceChanged += () => ConfigurePerf(state);
        _monitor = new UiResponsivenessMonitor(Dispatcher);

        await Task.Run(() => SourceListViewModel.MigrateLegacy(state));
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton(state);
        services.AddSingleton(theme);
        services.AddSingleton(new SnackbarMessageQueue(TimeSpan.FromSeconds(5)));
        services.AddSingleton<IUiDialogs, UiDialogs>();
        services.AddSingleton<IStartupRegistration, WindowsStartup>();
        services.AddSingleton<UpdateService>();
        services.AddSingleton<OverviewViewModel>();
        services.AddSingleton<AssistantViewModel>();
        services.AddSingleton<SearchViewModel>();
        services.AddSingleton<EvidenceViewModel>();
        services.AddSingleton<ProfilesViewModel>();
        services.AddSingleton<ServiceLinesViewModel>();
        services.AddSingleton<SourceRulesViewModel>();
        services.AddSingleton<SourceListViewModel>();
        services.AddSingleton<IngestViewModel>();
        services.AddSingleton<ReviewViewModel>();
        services.AddSingleton<ExportViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<HelpViewModel>();
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<MainWindow>();
        Services = services.BuildServiceProvider();

        var window = Services.GetRequiredService<MainWindow>();
        MainWindow = window;
        _settings = settings;
        window.Closing += (_, args) =>
        {
            if (_exiting || !settings.MinimizeToTray) return;
            args.Cancel = true;                                   // keep running in the notification area
            HideToTray();
        };
        window.StateChanged += (_, _) =>
        {
            if (window.WindowState == WindowState.Minimized && settings.MinimizeToTray && !_exiting) HideToTray();
        };
        window.Closed += (_, _) => Shutdown();
        if (minimized || settings.MinimizeToTray) EnsureTray();
        if (!minimized) window.Show();
        splash.Close();
        // Pages load their data in the background once visible: building the window runs no query, and a start in the
        // notification area reads nothing until the window is opened (ShowMainWindow).
        if (!minimized)
        {
            Services.GetRequiredService<MainViewModel>().ActivateCurrent();
            ShowNotice();
        }
        _instance.ListenForShow(ShowMainWindow);
        // Rewriting the AI tools' config files can wait until the window has drawn.
        _ = Dispatcher.BeginInvoke(MigrateMcpEntries, DispatcherPriority.ApplicationIdle);
        _ = Dispatcher.BeginInvoke(StartUpdates, DispatcherPriority.ApplicationIdle);
    }

    /// <summary>
    /// Self-update (installed copies only): the "start with Windows" entry follows the install folder, an older copy from the
    /// Inno Setup installer is offered for removal once (when the window is first seen), and the update timer starts.
    /// </summary>
    private void StartUpdates()
    {
        try
        {
            var updates = Services.GetRequiredService<UpdateService>();
            if (!updates.IsInstalled) return;
            StartupRegistration.Refresh();
            updates.Downloaded += version =>
            {
                if (MainWindow?.IsVisible != true) _tray?.Notify(Loc.F("Update.TrayReady", version));
            };
            // The timer first: the question below waits for an answer, and at a hidden start there is nobody to give one.
            updates.Start();
            _offerLegacy = true;
            if (MainWindow?.IsVisible == true) OfferLegacyOnce();
        }
        catch (Exception ex) { LogError("update", ex); }
    }

    private async void OfferLegacyOnce()
    {
        if (!_offerLegacy) return;
        _offerLegacy = false;
        try { await OfferLegacyRemovalAsync(); }
        catch (Exception ex) { LogError("update", ex); }
    }

    private async Task OfferLegacyRemovalAsync()
    {
        if (_settings is not { KeepLegacyInstall: false } settings || LegacyInstall.Find() is not { } copy) return;
        var ui = Services.GetRequiredService<IUiDialogs>();
        if (!ui.Confirm(Loc.T("Legacy.Title"), Loc.F("Legacy.Body", copy.InstallFolder)))
        {
            settings.KeepLegacyInstall = true;
            settings.Save();
            return;
        }
        var startup = StartupRegistration.IsEnabled();
        var removed = await Task.Run(() => LegacyInstall.Remove(copy));
        // The old uninstaller deletes the "start with Windows" entry and its own PATH entry: write ours again.
        if (startup) StartupRegistration.Set(true);
        try { UserPath.Add(AppContext.BaseDirectory.TrimEnd('\\', '/')); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException) { LogError("update", ex); }
        if (!removed)
        {
            ui.Error(Loc.T("Legacy.Title"), Loc.F("Legacy.Failed", copy.InstallFolder));
            return;
        }
        // AI tools configured with the old mailvault-mcp.exe now point at this copy.
        var changed = Services.GetRequiredService<AssistantViewModel>().UpdateInstalledEntries();
        ui.Info("", changed.Count > 0 ? Loc.F("Legacy.DoneMcp", string.Join(", ", changed)) : Loc.T("Legacy.Done"));
    }

    /// <summary>"Restart to update": exits for real (not to the tray); the update is installed on exit and the app reopens.</summary>
    public static void ExitForUpdate()
    {
        if (Current is App app) app._exiting = true;
        Current.Shutdown();
    }

    private UiResponsivenessMonitor? _monitor;
    private SingleInstance? _instance;
    private TrayIcon? _tray;
    private AppSettings? _settings;
    private bool _exiting, _trayHintShown, _offerLegacy;
    private string? _notice;

    private void EnsureTray() => _tray ??= new TrayIcon(ShowMainWindow, ExitApp);

    private void HideToTray()
    {
        EnsureTray();
        MainWindow?.Hide();
        if (_trayHintShown) return;
        _trayHintShown = true;
        _tray!.Notify(Loc.T("Tray.StillRunning"));
    }

    /// <summary>Brings the window back from the notification area (or from a second start of the app).</summary>
    public void ShowMainWindow()
    {
        if (MainWindow is not { } w) return;
        w.Show();
        if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
        w.Activate();
        Services.GetRequiredService<MainViewModel>().ActivateCurrent();
        ShowNotice();
        OfferLegacyOnce();
    }

    /// <summary>Something to tell the user that happened before a window was there.</summary>
    private void ShowNotice()
    {
        if (_notice is not { } notice) return;
        _notice = null;
        Services.GetRequiredService<IUiDialogs>().Info("", notice);
    }

    private void ExitApp()
    {
        _exiting = true;
        Shutdown();
    }

    /// <summary>Settings changed: the tray icon is shown while the app may keep running in the notification area.</summary>
    public static void ApplyBackgroundMode()
    {
        if (Current is not App app || app._settings is null) return;
        if (app._settings.MinimizeToTray) app.EnsureTray();
        else if (app.MainWindow?.IsVisible == true)
        {
            app._tray?.Dispose();
            app._tray = null;
        }
    }

    private static void ConfigurePerf(AppState state) => Core.Diagnostics.Perf.Configure(state.Workspace.LogsRoot, "desktop");

    /// <summary>
    /// After the rename to Mail Vault MCP, AI tools may still start the old "mailvault" server (mailvault.exe, removed by the
    /// installer): point them at mailvault-mcp.exe once. Other MCP entries are never touched.
    /// </summary>
    private void MigrateMcpEntries()
    {
        try
        {
            var changed = Services.GetRequiredService<AssistantViewModel>().UpdateInstalledEntries(legacyOnly: true);
            if (changed.Count == 0) return;
            var notice = Loc.F("Mcp.Migrated", string.Join(", ", changed));
            if (MainWindow?.IsVisible == true) Services.GetRequiredService<IUiDialogs>().Info("", notice);
            else _notice = _notice is null ? notice : _notice + "\n" + notice;   // a snackbar in a hidden window is never seen: shown when the window opens
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Services.GetService<AppState>()?.Workspace.Log("mcp", "migrate: " + ex.Message);
        }
    }

    /// <summary>Restarts the application (used after switching UI language).</summary>
    public static void Restart()
    {
        if (Current is App app)
        {
            app._exiting = true;
            app._instance?.Release();          // the new copy must not hand over to this one
        }
        // A downloaded update waits for the next exit: the new copy is already starting.
        (Services?.GetService(typeof(UpdateService)) as UpdateService)?.SuppressApplyOnExit();
        if (Environment.ProcessPath is { } exe)
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory });
        Current.Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // A downloaded version is installed after this process ends (UpdateService decides whether it may).
        try { (Services?.GetService(typeof(UpdateService)) as UpdateService)?.ApplyOnExit(); }
        catch (Exception ex) { LogError("update", ex); }
        _monitor?.Dispose();
        _tray?.Dispose();
        _instance?.Dispose();
        (Services as IDisposable)?.Dispose();
        base.OnExit(e);
    }

    /// <summary>Writes an exception to the workspace log (logs\app_*.log); never throws.</summary>
    internal static void LogError(string scope, Exception ex)
    {
        try { Services?.GetService<AppState>()?.Workspace.Log(scope, ex.ToString()); } catch (Exception) { }
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogError("app", e.Exception);
        // Reflection/dispatcher wrappers ("Exception has been thrown by the target of an invocation") hide the real cause.
        var cause = e.Exception is System.Reflection.TargetInvocationException or AggregateException ? e.Exception.GetBaseException() : e.Exception;
        MessageBox.Show(Loc.F("App.ErrorBody", cause.Message), Loc.T("App.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
