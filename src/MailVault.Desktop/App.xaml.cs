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

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandled;
        Core.Text.TextNormalizer.EnsureCodePages();

        var settings = AppSettings.Load();
        Loc.Load(settings.Language);
        var theme = new ThemeService();
        theme.Apply(settings.Theme);

        AppState state;
        try { state = new AppState(settings); }
        catch (Exception ex) when (ex is InvalidOperationException or System.IO.IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(Loc.F("App.WorkspaceFallback", settings.WorkspaceFolder, ex.Message), "Mail Vault CLI",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            settings.WorkspaceFolder = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MailVault", "workspace");
            state = new AppState(settings);
        }

        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton(state);
        services.AddSingleton(theme);
        services.AddSingleton(new SnackbarMessageQueue(TimeSpan.FromSeconds(5)));
        services.AddSingleton<IUiDialogs, UiDialogs>();
        services.AddSingleton<SourceRulesViewModel>();
        services.AddSingleton<IngestViewModel>();
        services.AddSingleton<ReviewViewModel>();
        services.AddSingleton<ExportViewModel>();
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<MainWindow>();
        Services = services.BuildServiceProvider();

        var window = Services.GetRequiredService<MainWindow>();
        MainWindow = window;
        window.Show();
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
