using Microsoft.Data.Sqlite;

namespace MailVault.Core.Data;

/// <summary>
/// Lets a caller stop the SQLite work it started. Inside <see cref="Scope"/> every connection opened by
/// <see cref="StateDatabase.Open"/> is interrupted (<c>sqlite3_interrupt</c>) when the token is cancelled: the running
/// statement fails with SQLITE_INTERRUPT (9) and its transaction rolls back. The desktop uses it so a search the user
/// replaced stops reading the disk instead of competing with the new one, and MCP look-up tools stop when the client cancels
/// or gives up. Jobs never open a scope.
/// </summary>
public static class SqliteCancel
{
    private static readonly AsyncLocal<CancellationToken> Current = new();

    /// <summary>Connections opened in this flow (including awaited and <c>Task.Run</c> work started inside) obey <paramref name="ct"/>.</summary>
    public static IDisposable Scope(CancellationToken ct)
    {
        var previous = Current.Value;
        Current.Value = ct;
        return new Restore(previous);
    }

    public static CancellationToken CurrentToken => Current.Value;

    public static bool IsInterrupted(Exception ex) => ex is SqliteException { SqliteErrorCode: 9 };

    private sealed class Restore(CancellationToken previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}

/// <summary>
/// A connection interrupted when its token is cancelled. The registration is removed in <see cref="Close"/> before the
/// handle goes back to the pool, so a late cancellation can never interrupt another caller's statement.
/// </summary>
internal sealed class CancellableSqliteConnection(string connectionString) : SqliteConnection(connectionString)
{
    private readonly Lock _gate = new();
    private CancellationTokenRegistration _registration;
    private bool _open;

    public void Watch(CancellationToken ct)
    {
        lock (_gate) _open = true;
        _registration = ct.Register(Interrupt);
    }

    private void Interrupt()
    {
        lock (_gate)
            if (_open && Handle is { } h)
                SQLitePCL.raw.sqlite3_interrupt(h);
    }

    public override void Close()
    {
        lock (_gate) _open = false;
        _registration.Dispose();
        base.Close();
    }
}
