using CommunityToolkit.Mvvm.ComponentModel;
using MailVault.Core;
using MailVault.Core.Data;
using MailVault.Core.Diagnostics;

namespace MailVault.Desktop.Services;

/// <summary>
/// Runs database work off the UI thread. The workspace database can be large and busy (an MCP job writing it), so a page
/// never queries it on the Dispatcher: <see cref="BackgroundLoader"/> loads page data, <see cref="WriteAsync{T}"/> runs a
/// write the user clicked with a short lock wait, so a long job elsewhere shows "busy" instead of freezing the window.
/// </summary>
public static class UiTask
{
    /// <summary>How long a write the user clicked may wait for another session's write lock.</summary>
    public static TimeSpan UserWriteWait { get; set; } = TimeSpan.FromSeconds(5);

    public static Task<T> WriteAsync<T>(string name, Func<T> work) => Task.Run(() =>
    {
        using var limit = SqliteBusy.Limit(UserWriteWait);
        using var perf = Perf.Measure(name);
        return work();
    });

    public static Task WriteAsync(string name, Action work) => WriteAsync(name, () => { work(); return 0; });

    /// <summary>Runs a task without awaiting it; an exception still reaches the app's error handler on the UI thread.</summary>
    public static async void Forget(Task task) => await task;

    public static Task<T> ReadAsync<T>(string name, Func<T> work) => Task.Run(() =>
    {
        using var perf = Perf.Measure(name);
        return work();
    });

    /// <summary>
    /// Runs a write; on success returns true. When the database stays locked by another session it tells the user who holds
    /// the workspace (when known) and returns false — nothing was saved, nothing hangs.
    /// </summary>
    public static async Task<bool> TryWriteAsync(IUiDialogs ui, string title, Workspace workspace, string name, Action work)
    {
        try
        {
            await WriteAsync(name, work);
            return true;
        }
        catch (Exception ex) when (SqliteBusy.IsBusy(ex) || ex is WorkspaceBusyException)
        {
            ShowBusy(ui, title, workspace, ex);
            return false;
        }
    }

    public static void ShowBusy(IUiDialogs ui, string title, Workspace workspace, Exception ex)
    {
        var holder = ex is WorkspaceBusyException wb ? wb.Holder : WorkspaceLock.CurrentHolder(workspace);
        ui.Error(title, holder is null ? Loc.T("Common.DbBusy") : Loc.F("Common.WorkspaceBusy", holder));
    }
}

/// <summary>True while any page loads data in the background (thin progress bar at the top of the window).</summary>
public sealed partial class UiActivity : ObservableObject
{
    public static UiActivity Instance { get; } = new();
    private int _count;

    [ObservableProperty] public partial bool IsBusy { get; private set; }

    internal void Begin() => IsBusy = ++_count > 0;
    internal void End() => IsBusy = --_count > 0;
}

/// <summary>
/// Loads page data in the background. Only the latest request applies its result (an older one finishing late is
/// dropped), and <see cref="IsBusy"/> drives the page's progress bar. Errors surface on the UI thread as before.
/// With <paramref name="cancelPrevious"/> a new request also interrupts the SQLite statements of the one it replaces
/// (<see cref="SqliteCancel"/>), so a heavy query the user superseded (a search) stops using the disk at once.
/// Only for read-only work.
/// </summary>
public sealed partial class BackgroundLoader(bool cancelPrevious = false) : ObservableObject
{
    private int _version;
    private int _running;
    private CancellationTokenSource? _cts;

    [ObservableProperty] public partial bool IsBusy { get; set; }

    /// <summary>Starts a load and returns at once (for property-changed handlers and navigation).</summary>
    public async void Start<T>(string name, Func<T> work, Action<T> apply) => await RunAsync(name, work, apply);

    public async Task RunAsync<T>(string name, Func<T> work, Action<T> apply)
    {
        var version = Interlocked.Increment(ref _version);
        var cts = cancelPrevious ? Replace(new CancellationTokenSource()) : null;
        _running++;
        IsBusy = true;
        UiActivity.Instance.Begin();
        try
        {
            T result;
            try
            {
                result = cts is null
                    ? await UiTask.ReadAsync(name, work)
                    : await UiTask.ReadAsync(name, () =>
                    {
                        using var scope = SqliteCancel.Scope(cts.Token);
                        return work();
                    });
            }
            catch (Exception ex) when (cts is { IsCancellationRequested: true } && (ex is OperationCanceledException || SqliteCancel.IsInterrupted(ex)))
            {
                return; // replaced by a newer request
            }
            if (version != Volatile.Read(ref _version)) return;
            using var perf = Perf.Measure(name + ".apply");
            apply(result);
        }
        finally
        {
            if (--_running == 0) IsBusy = false;
            UiActivity.Instance.End();
            // Each load disposes its own source, replaced or not; a newer load cancelling it late finds it disposed (Cancel).
            if (cts is not null)
            {
                Interlocked.CompareExchange(ref _cts, null, cts);
                cts.Dispose();
            }
        }
    }

    private CancellationTokenSource Replace(CancellationTokenSource next)
    {
        Cancel(Interlocked.Exchange(ref _cts, next));
        return next;
    }

    private static void Cancel(CancellationTokenSource? cts)
    {
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }   // its load has just ended
    }

    /// <summary>Drops results of loads still running (e.g. the workspace changed) and interrupts them when cancellable.</summary>
    public void Invalidate()
    {
        Interlocked.Increment(ref _version);
        if (cancelPrevious) Cancel(Interlocked.Exchange(ref _cts, null));
    }
}
