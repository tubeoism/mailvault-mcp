using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace MailVault.Core.Data;

/// <summary>
/// Retries a whole unit of work when SQLite reports SQLITE_BUSY (5) or SQLITE_LOCKED (6) after its own busy timeout —
/// e.g. while the MCP server or a short review write holds the write lock. Units passed here run in their own
/// transaction, so a retry repeats them from scratch (ingest batches are idempotent: duplicates only add occurrences,
/// .eml files are rewritten in place).
/// </summary>
public static class SqliteBusy
{
    public static TimeSpan MaxWait { get; set; } = TimeSpan.FromMinutes(3);

    public static bool IsBusy(Exception ex) => ex is SqliteException { SqliteErrorCode: 5 or 6 };

    public static T Retry<T>(Func<T> work)
    {
        var sw = Stopwatch.StartNew();
        var delay = TimeSpan.FromMilliseconds(500);
        while (true)
        {
            try { return work(); }
            catch (SqliteException ex) when (IsBusy(ex) && sw.Elapsed < MaxWait)
            {
                Thread.Sleep(delay);
                delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 10_000));
            }
        }
    }

    public static void Retry(Action work) => Retry(() => { work(); return 0; });
}
