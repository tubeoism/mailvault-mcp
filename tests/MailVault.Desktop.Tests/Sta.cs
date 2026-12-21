using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Windows;

namespace MailVault.Desktop.Tests;

/// <summary>
/// Runs test code on one shared STA thread that owns the WPF <see cref="Application"/> of the desktop app (an application
/// can be created once per process). Its resources are App.xaml plus the Vietnamese strings and the light palette, as at start-up.
/// The thread takes work from a queue instead of running the WPF dispatcher: the Application constructor queues the app's
/// start-up (single instance, workspace, main window), which must never run inside the tests. Views are only built and
/// measured, which needs no dispatcher loop. The app names its own assembly in resource URIs (<c>/mailvault;component/…</c>),
/// so they resolve under the test host too.
/// </summary>
internal static class Sta
{
    private static readonly BlockingCollection<Action> Work = new();
    private static readonly Lazy<Thread> Ui = new(Start);

    private static Thread Start()
    {
        Exception? failure = null;
        using var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            try
            {
                var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.InitializeComponent();
                Services.Loc.Load("vi");
                new Services.ThemeService().Apply(Services.ThemeMode.Light);
            }
            catch (Exception ex) { failure = ex; }
            finally { ready.Set(); }
            if (failure is not null) return;
            foreach (var action in Work.GetConsumingEnumerable()) action();
        })
        { IsBackground = true, Name = "WPF test UI" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        return thread;
    }

    /// <summary>Runs <paramref name="action"/> on the UI thread and rethrows what it throws.</summary>
    public static void Run(Action action)
    {
        _ = Ui.Value;
        Exception? failure = null;
        using var done = new ManualResetEventSlim();
        Work.Add(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
            finally { done.Set(); }
        });
        done.Wait();
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
