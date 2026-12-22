using System.Diagnostics;
using MailVault.Core.Diagnostics;
using Microsoft.Data.Sqlite;

namespace MailVault.Core.Data;

/// <summary>
/// Retries a whole unit of work when SQLite reports SQLITE_BUSY (5) or SQLITE_LOCKED (6) after its own busy timeout —
/// e.g. while the MCP server or a short review write holds the write lock. Units passed here run in their own
/// transaction, so a retry repeats them from scratch (ingest batches are idempotent: duplicates only add occurrences,
/// a staged .eml that is already in place is checked, not written again).
/// </summary>
public static class SqliteBusy
{
    private static readonly AsyncLocal<TimeSpan?> Limited = new();

    public static TimeSpan MaxWait { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Caps how long work started inside the returned scope may wait for a lock: both SQLite's busy timeout on new
    /// connections and the retries here. The desktop wraps user-clicked writes in it so a long MCP job turns into a
    /// "workspace busy" message instead of a frozen window. Flows into awaited and <c>Task.Run</c> work started inside.
    /// </summary>
    public static IDisposable Limit(TimeSpan maxWait)
    {
        var previous = Limited.Value;
        Limited.Value = previous is { } p && p < maxWait ? p : maxWait;
        return new Restore(previous);
    }

    /// <summary>The cap set by <see cref="Limit"/> for the current flow, if any.</summary>
    public static TimeSpan? CurrentLimit => Limited.Value;

    private static TimeSpan EffectiveMaxWait => Limited.Value is { } l && l < MaxWait ? l : MaxWait;

    public static bool IsBusy(Exception ex) => ex is SqliteException { SqliteErrorCode: 5 or 6 };

    public static T Retry<T>(Func<T> work)
    {
        var sw = Stopwatch.StartNew();
        var max = EffectiveMaxWait;
        var delay = TimeSpan.FromMilliseconds(Limited.Value is null ? 500 : 100);
        var attempts = 0;
        while (true)
        {
            try
            {
                var result = work();
                if (attempts > 0) Perf.Write($"{(Perf.OnUiThread ? "ui" : "bg")} busy-retry ok after {attempts} retries, {(long)sw.Elapsed.TotalMilliseconds}ms");
                return result;
            }
            catch (SqliteException ex) when (IsBusy(ex) && sw.Elapsed + delay < max)
            {
                attempts++;
                Thread.Sleep(delay);
                delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 10_000));
            }
            catch (SqliteException ex) when (IsBusy(ex))
            {
                Perf.Write($"{(Perf.OnUiThread ? "ui" : "bg")} busy-retry gave up after {attempts} retries, {(long)sw.Elapsed.TotalMilliseconds}ms");
                throw;
            }
        }
    }

    public static void Retry(Action work) => Retry(() => { work(); return 0; });

    private sealed class Restore(TimeSpan? previous) : IDisposable
    {
        public void Dispose() => Limited.Value = previous;
    }
}
