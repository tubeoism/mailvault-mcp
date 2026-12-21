using System.Runtime.ExceptionServices;
using System.Windows;

namespace MailVault.Desktop.Tests;

/// <summary>
/// Runs test code on one shared STA thread that owns the WPF <see cref="Application"/> of the desktop app (an application
/// can be created once per process). Its resources are App.xaml plus the Vietnamese strings and the light palette, as at start-up.
/// </summary>
internal static class Sta
{
    private static readonly Lazy<(Thread Thread, System.Windows.Threading.Dispatcher Dispatcher)> Ui = new(Start);

    private static (Thread, System.Windows.Threading.Dispatcher) Start()
    {
        System.Windows.Threading.Dispatcher? dispatcher = null;
        Exception? failure = null;
        using var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            try
            {
                // pack://application:,,,/ URIs (strings, palettes) resolve against the desktop assembly, not the test host.
                // WPF may already have set it from the same assembly; it can be set only once.
                if (!ReferenceEquals(ResourceAssemblyOrNull(), typeof(App).Assembly)) Application.ResourceAssembly = typeof(App).Assembly;
                var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.InitializeComponent();
                Services.Loc.Load("vi");
                new Services.ThemeService().Apply(Services.ThemeMode.Light);
                dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            }
            catch (Exception ex) { failure = ex; }
            finally { ready.Set(); }
            if (failure is null) System.Windows.Threading.Dispatcher.Run();
        })
        { IsBackground = true, Name = "WPF test UI" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        return (thread, dispatcher!);
    }

    private static System.Reflection.Assembly? ResourceAssemblyOrNull()
    {
        try { return Application.ResourceAssembly; }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>Runs <paramref name="action"/> on the UI thread and rethrows what it throws.</summary>
    public static void Run(Action action)
    {
        Exception? failure = null;
        Ui.Value.Dispatcher.Invoke(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
        });
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
