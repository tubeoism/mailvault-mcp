using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using MaterialDesignThemes.Wpf;
using Microsoft.Extensions.DependencyInjection;
using MailVault.Desktop.Services;
using MailVault.Desktop.ViewModels;

namespace MailVault.Desktop;

public partial class App : Application
{
    public static IServiceProvider Services { get; private set; } = null!;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandled;
        Core.Text.TextNormalizer.EnsureCodePages();
        // Until the main window exists, closing the splash must not end the app.
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        var settings = AppSettings.Load();
        Loc.Load(settings.Language);
        var theme = new ThemeService();
        theme.Apply(settings.Theme);

        // Opening a large workspace (schema upgrade, statistics) can take a while: never do it on the UI thread.
        var splash = new SplashWindow(Loc.F("App.OpeningWorkspace", settings.WorkspaceFolder));
        splash.Show();

        AppState state;
        try
        {
            state = await Task.Run(() => new AppState(settings));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.IO.IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(splash, Loc.F("App.WorkspaceFallback", settings.WorkspaceFolder, ex.Message), "Mail Vault CLI",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            settings.WorkspaceFolder = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MailVault", "workspace");
            state = await Task.Run(() => new AppState(settings));
        }

        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton(state);
        services.AddSingleton(theme);
        services.AddSingleton(new SnackbarMessageQueue(TimeSpan.FromSeconds(5)));
        services.AddSingleton<IUiDialogs, UiDialogs>();
        services.AddSingleton<OverviewViewModel>();
        services.AddSingleton<AssistantViewModel>();
        services.AddSingleton<SearchViewModel>();
        services.AddSingleton<EvidenceViewModel>();
        services.AddSingleton<ProfilesViewModel>();
        services.AddSingleton<SourceRulesViewModel>();
        services.AddSingleton<IngestViewModel>();
        services.AddSingleton<ReviewViewModel>();
        services.AddSingleton<ExportViewModel>();
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<MainWindow>();
        Services = services.BuildServiceProvider();

        var window = Services.GetRequiredService<MainWindow>();
        MainWindow = window;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        window.Show();
        splash.Close();
    }

    /// <summary>Restarts the application (used after switching UI language).</summary>
    public static void Restart()
    {
        if (Environment.ProcessPath is { } exe)
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory });
        Current.Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        (Services as IDisposable)?.Dispose();
        base.OnExit(e);
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try { Services?.GetService<AppState>()?.Workspace.Log("app", e.Exception.ToString()); } catch (Exception) { }
        MessageBox.Show(e.Exception.Message, Loc.T("App.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
