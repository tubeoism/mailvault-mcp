using System.Diagnostics;
using System.Windows.Threading;
using MailVault.Core.Diagnostics;

namespace MailVault.Desktop.Services;

/// <summary>
/// Measures how long the UI thread takes to run a tiny posted item. When it is late by more than <see cref="StallMs"/>
/// (the window would show "Not Responding" after ~5 s) one <c>ui_stall</c> line goes to <c>logs\perf_*.log</c> with the
/// scope that was running on the UI thread, so a freeze on a user's machine can be traced without a debugger.
/// </summary>
public sealed class UiResponsivenessMonitor : IDisposable
{
    public const int IntervalMs = 250, StallMs = 500;
    private readonly Dispatcher _dispatcher;
    private readonly Thread _thread;
    private volatile bool _stop;

    public UiResponsivenessMonitor(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _thread = new Thread(Loop) { IsBackground = true, Name = "UiResponsivenessMonitor", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    private void Loop()
    {
        while (!_stop)
        {
            Thread.Sleep(IntervalMs);
            var sw = Stopwatch.StartNew();
            string? scopeWhileWaiting = null;
            var op = _dispatcher.BeginInvoke(DispatcherPriority.Input, () => { });
            // Sample the running scope while waiting: by the time the item runs, the slow call has already returned.
            while (op.Status is DispatcherOperationStatus.Pending or DispatcherOperationStatus.Executing && !_stop)
            {
                if (op.Wait(TimeSpan.FromMilliseconds(StallMs / 2)) == DispatcherOperationStatus.Completed) break;
                scopeWhileWaiting ??= Perf.CurrentUiScope;
            }
            var ms = (long)sw.Elapsed.TotalMilliseconds;
            if (ms >= StallMs && !_stop)
                Perf.Write($"ui ui_stall {ms}ms scope={scopeWhileWaiting ?? "(none: WPF layout/render or untimed code)"}");
        }
    }

    public void Dispose() => _stop = true;
}
