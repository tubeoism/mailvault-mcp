using System.Diagnostics;
using Dapper;
using MailVault.Core.Data;
using Microsoft.Data.Sqlite;

namespace MailVault.Tests.Data;

public class SqliteCancelTests
{
    // Counts to a billion: runs for many seconds unless interrupted.
    private const string Slow = "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1000000000) SELECT COUNT(*) FROM n";

    [Fact]
    public async Task Cancelling_the_scope_interrupts_a_running_statement()
    {
        using var ws = new TempWorkspace();
        using var cts = new CancellationTokenSource();
        var sw = Stopwatch.StartNew();
        var run = Task.Run(() =>
        {
            using var scope = SqliteCancel.Scope(cts.Token);
            using var c = ws.Repo.Db.Open();
            return c.ExecuteScalar<long>(Slow);
        });
        await Task.Delay(200);
        cts.Cancel();
        var ex = await Assert.ThrowsAsync<SqliteException>(() => run);
        Assert.True(SqliteCancel.IsInterrupted(ex));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void A_cancellation_after_close_never_reaches_the_next_user_of_the_pooled_connection()
    {
        using var ws = new TempWorkspace();
        using var cts = new CancellationTokenSource();
        using (SqliteCancel.Scope(cts.Token))
        using (var c = ws.Repo.Db.Open())
            Assert.Equal(1, c.ExecuteScalar<long>("SELECT 1"));
        cts.Cancel(); // the connection above is back in the pool
        using var next = ws.Repo.Db.Open();
        Assert.Equal(55, next.ExecuteScalar<long>("WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 10) SELECT SUM(i) FROM n"));
    }

    [Fact]
    public void Opening_in_a_cancelled_scope_throws_before_any_work()
    {
        using var ws = new TempWorkspace();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using var scope = SqliteCancel.Scope(cts.Token);
        Assert.Throws<OperationCanceledException>(() => ws.Repo.Db.Open());
    }
}
