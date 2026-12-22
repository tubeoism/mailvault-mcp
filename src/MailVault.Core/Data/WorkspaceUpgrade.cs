using System.Diagnostics;

namespace MailVault.Core.Data;

/// <summary>
/// The database upgrade (backup + schema migrations) the MCP server runs in the background, so it can answer the client's
/// <c>initialize</c> at once: on a large workspace the backup alone takes minutes, longer than AI tools wait for a server
/// to start. Until the upgrade is done every tool call waits briefly, then fails with <see cref="WorkspaceUpgradingException"/>
/// ("retry later") — no tool ever reads or writes a database whose schema is not current. The upgrade itself is unchanged
/// (<see cref="StateDatabase.Migrate(IProgress{string})"/>: backup first, then the migrations in order).
/// </summary>
public sealed class WorkspaceUpgrade
{
    public enum UpgradeState { Running, Ready, Failed }

    private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private volatile string _phase = "starting";
    private volatile UpgradeState _state = UpgradeState.Running;
    private Exception? _error;
    private TimeSpan _took;

    private WorkspaceUpgrade() { }

    /// <summary>Nothing to upgrade (the CLI migrates before it runs a command; tests).</summary>
    public static WorkspaceUpgrade Completed { get; } = CreateCompleted();

    private static WorkspaceUpgrade CreateCompleted()
    {
        var u = new WorkspaceUpgrade();
        u.Finish(null);
        return u;
    }

    /// <summary>
    /// Starts <paramref name="work"/> (normally <c>db.Migrate(progress)</c> followed by the checks that need the current
    /// schema) on a background thread. Progress messages become the phase shown in the "upgrading" error.
    /// </summary>
    public static WorkspaceUpgrade Start(Action<IProgress<string>> work)
    {
        var u = new WorkspaceUpgrade();
        var progress = new Progress(u);
        _ = Task.Run(() =>
        {
            try { work(progress); u.Finish(null); }
            catch (Exception ex) { u.Finish(ex); }
        });
        return u;
    }

    public UpgradeState State => _state;
    public string Phase => _phase;
    public Exception? Error => _error;
    /// <summary>Time since the upgrade started, or how long it took once finished.</summary>
    public TimeSpan Elapsed => _state == UpgradeState.Running ? _clock.Elapsed : _took;
    /// <summary>Completes when the upgrade finished, successfully or not (never faults).</summary>
    public Task Completion => _done.Task;

    /// <summary>
    /// Returns when the database is ready; waits at most <paramref name="wait"/> for a running upgrade. Stops waiting when <paramref name="ct"/> is cancelled. Throws
    /// <see cref="WorkspaceUpgradingException"/> while it still runs and <see cref="WorkspaceUpgradeFailedException"/> if it failed.
    /// </summary>
    public void EnsureReady(TimeSpan wait, CancellationToken ct = default)
    {
        if (_state == UpgradeState.Running && wait > TimeSpan.Zero) _done.Task.Wait((int)wait.TotalMilliseconds, ct);
        switch (_state)
        {
            case UpgradeState.Ready: return;
            case UpgradeState.Failed: throw new WorkspaceUpgradeFailedException(_error!);
            default: throw new WorkspaceUpgradingException(_phase, _clock.Elapsed);
        }
    }

    private void Finish(Exception? error)
    {
        _took = _clock.Elapsed;
        _error = error;
        _state = error is null ? UpgradeState.Ready : UpgradeState.Failed;
        _phase = error is null ? "done" : "failed";
        _done.TrySetResult();
    }

    private sealed class Progress(WorkspaceUpgrade owner) : IProgress<string>
    {
        public void Report(string value) => owner._phase = value;
    }
}

/// <summary>The workspace database is still being upgraded: a tool call can be retried in a minute.</summary>
public sealed class WorkspaceUpgradingException(string phase, TimeSpan elapsed) : InvalidOperationException(
    $"Mail Vault is upgrading the workspace database after an update ({phase}; running for {(int)elapsed.TotalSeconds} s). " +
    "A copy of the database is made first, so on a large workspace this can take several minutes; it happens only once. " +
    "Nothing was read or changed. Wait about a minute, then retry this call; tell the user the archive is being upgraded.")
{
    public string Phase { get; } = phase;
    public TimeSpan Elapsed { get; } = elapsed;
}

/// <summary>
/// The upgrade (or a check that follows it) failed. Migration steps are transactions, so the database is at the last step
/// that completed, and a copy was made before the first one.
/// </summary>
public sealed class WorkspaceUpgradeFailedException(Exception error) : InvalidOperationException(
    $"Mail Vault could not prepare the workspace database: {error.Message} Before an upgrade the database is copied to the " +
    $"'{StateDatabase.BackupFolder}' folder next to it. Ask the user to close other Mail Vault windows and open the Mail Vault " +
    "desktop app (it upgrades the workspace and shows the error), then restart this MCP server.", error);
