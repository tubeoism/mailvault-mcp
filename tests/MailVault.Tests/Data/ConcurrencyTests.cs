using Dapper;
using MailVault.Core;
using MailVault.Core.Data;
using MailVault.Ingestion;

namespace MailVault.Tests.Data;

public class WorkspaceLockTests
{
    [Fact]
    public void Second_session_is_refused_until_the_first_releases()
    {
        using var ws = new TempWorkspace();
        var first = WorkspaceLock.Acquire(ws.Workspace, "test: scan");
        var ex = Assert.Throws<WorkspaceBusyException>(() => WorkspaceLock.Acquire(ws.Workspace, "test: export"));
        Assert.Contains("test: scan", ex.Holder);
        first.Dispose();
        using var second = WorkspaceLock.Acquire(ws.Workspace, "test: export");
    }
}

public class SqliteBusyTests
{
    [Fact]
    public async Task Writes_wait_for_another_writer_instead_of_failing()
    {
        using var ws = new TempWorkspace();
        var id = ws.Repo.UpsertSource(Path.Combine(ws.Root, "a.pst"), 1, DateTime.UtcNow);

        // Another connection holds the write lock longer than this connection's busy timeout.
        var db = new StateDatabase(ws.Workspace.DatabasePath);
        using var holder = db.Open();
        holder.Execute("PRAGMA busy_timeout=0");
        using var tx = holder.BeginTransaction();
        holder.Execute("UPDATE sources SET total_items=1", transaction: tx);

        var shortTimeout = new Repository(new StateDatabase(ws.Workspace.DatabasePath, busyTimeoutSeconds: 1));
        var write = Task.Run(() => shortTimeout.SetSourceStatus(id, "running"));
        await Task.Delay(2500);
        Assert.False(write.IsCompleted);          // still waiting (retrying), not failed
        tx.Commit();
        await write.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("running", ws.Repo.GetSources().Single().Status);
    }

    [Fact]
    public void Busy_errors_are_recognised()
    {
        Assert.True(SqliteBusy.IsBusy(new Microsoft.Data.Sqlite.SqliteException("locked", 5)));
        Assert.False(SqliteBusy.IsBusy(new Microsoft.Data.Sqlite.SqliteException("constraint", 19)));
    }
}

public class SourceStatusTests
{
    [Fact]
    public void Stale_errors_are_cleared_and_interrupted_sources_reset()
    {
        using var ws = new TempWorkspace();
        var id = ws.Repo.UpsertSource(Path.Combine(ws.Root, "a.pst"), 1, DateTime.UtcNow);
        ws.Repo.SetSourceStatus(id, "failed", "database is locked");
        ws.Repo.SetSourceStatus(id, "running");
        Assert.Null(ws.Repo.GetSources().Single().LastError);

        Assert.Equal(1, ws.Repo.ResetInterruptedSources());   // e.g. the app was killed mid-scan
        Assert.Equal("pending", ws.Repo.GetSources().Single().Status);

        ws.Repo.SetSourceStatus(id, "failed", "locked by Outlook");
        Assert.Equal("locked by Outlook", ws.Repo.GetSources().Single().LastError);
    }
}

public class PstMemoryTests
{
    [Fact]
    public void Mapped_messages_release_their_content()
    {
        var m = new XstReader.Message { Body = new string('x', 10_000), BodyHtml = "<p>x</p>", Html = new byte[10_000], RtfCompressed = new byte[10] };
        m.Properties.Add(new XstReader.Property());
        m.Recipients.Add(new XstReader.Recipient());
        PstMailSource.ReleaseMappedContent(m);
        Assert.Null(m.Body);
        Assert.Null(m.BodyHtml);
        Assert.Null(m.Html);
        Assert.Null(m.RtfCompressed);
        Assert.Empty(m.Properties);
        Assert.Empty(m.Recipients);
    }
}
