using Dapper;
using MailVault.Core.Data;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MailVault.Tests.Data;

/// <summary>
/// The MCP server answers <c>initialize</c> at once and upgrades the database in the background: until the upgrade is done
/// every tool call gets "upgrading, retry later", never a half-migrated database.
/// </summary>
public class WorkspaceUpgradeTests
{
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);

    [Fact]
    public void Completed_IsReadyAtOnce()
    {
        WorkspaceUpgrade.Completed.EnsureReady(TimeSpan.Zero);
        Assert.Equal(WorkspaceUpgrade.UpgradeState.Ready, WorkspaceUpgrade.Completed.State);
    }

    [Fact]
    public async Task WhileRunning_CallsFailWithUpgradingAndThePhase_ThenSucceedOnceDone()
    {
        using var phaseReported = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var upgrade = WorkspaceUpgrade.Start(progress =>
        {
            progress.Report("applying schema migration v18 of 18");
            phaseReported.Set();
            release.Wait(Long);
        });
        Assert.True(phaseReported.Wait(Long));

        Assert.Equal(WorkspaceUpgrade.UpgradeState.Running, upgrade.State);
        var ex = Assert.Throws<WorkspaceUpgradingException>(() => upgrade.EnsureReady(TimeSpan.FromMilliseconds(50)));
        Assert.Contains("v18 of 18", ex.Message);
        Assert.Contains("retry", ex.Message);
        Assert.IsAssignableFrom<InvalidOperationException>(ex);        // McpContext.Run turns it into a readable tool error

        release.Set();
        await upgrade.Completion.WaitAsync(Long);
        upgrade.EnsureReady(TimeSpan.Zero);
        Assert.Equal(WorkspaceUpgrade.UpgradeState.Ready, upgrade.State);
    }

    [Fact]
    public async Task EnsureReady_StopsWaitingWhenTheClientCancels()
    {
        using var release = new ManualResetEventSlim();
        var upgrade = WorkspaceUpgrade.Start(_ => release.Wait(Long));
        using var cts = new CancellationTokenSource(50);
        Assert.ThrowsAny<OperationCanceledException>(() => upgrade.EnsureReady(Long, cts.Token));
        release.Set();
        await upgrade.Completion.WaitAsync(Long);
    }

    [Fact]
    public void EnsureReady_WaitsForAShortUpgrade()
    {
        var upgrade = WorkspaceUpgrade.Start(_ => Thread.Sleep(200));
        upgrade.EnsureReady(Long);                                     // no "retry later" for an upgrade that ends in time
        Assert.Equal(WorkspaceUpgrade.UpgradeState.Ready, upgrade.State);
    }

    [Fact]
    public async Task Failure_IsReportedToEveryCall()
    {
        var upgrade = WorkspaceUpgrade.Start(_ => throw new IOException("disk full"));
        await upgrade.Completion.WaitAsync(Long);

        Assert.Equal(WorkspaceUpgrade.UpgradeState.Failed, upgrade.State);
        var ex = Assert.Throws<WorkspaceUpgradeFailedException>(() => upgrade.EnsureReady(TimeSpan.Zero));
        Assert.Contains("disk full", ex.Message);
        Assert.Contains(StateDatabase.BackupFolder, ex.Message);
        Assert.Throws<WorkspaceUpgradeFailedException>(() => upgrade.EnsureReady(TimeSpan.Zero));
    }

    [Fact]
    public async Task BackgroundMigration_BacksUpFirst_ThenReachesTheCurrentSchema()
    {
        var root = Path.Combine(Path.GetTempPath(), "mailvault-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var db = new StateDatabase(Path.Combine(root, StateDatabase.FileName));
            db.Migrate(7);                                             // a workspace from an older version
            Assert.True(db.PendingMigrations() > 0);

            var phases = new List<string>();
            var upgrade = WorkspaceUpgrade.Start(progress => db.Migrate(new Recorder(progress, phases)));
            await upgrade.Completion.WaitAsync(Long);

            upgrade.EnsureReady(TimeSpan.Zero);
            Assert.Equal(0, db.PendingMigrations());
            Assert.StartsWith("backing up", phases[0]);                // the copy is made before the schema changes
            Assert.Contains(phases, p => p.StartsWith("applying schema migration v8", StringComparison.Ordinal));
            Assert.Single(Directory.GetFiles(Path.Combine(root, StateDatabase.BackupFolder), "mailvault_state_before-v*.db"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task TwoProcessesUpgradingAtOnce_ApplyEachMigrationOnce()
    {
        // Two MCP servers (or the desktop app and a server) may start on an old workspace at the same time.
        var root = Path.Combine(Path.GetTempPath(), "mailvault-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, StateDatabase.FileName);
            new StateDatabase(path).Migrate(7);

            await Task.WhenAll(
                Task.Run(() => new StateDatabase(path).Migrate()),
                Task.Run(() => new StateDatabase(path).Migrate())).WaitAsync(TimeSpan.FromMinutes(2));

            var db = new StateDatabase(path);
            Assert.Equal(0, db.PendingMigrations());
            using var c = db.Open();
            Assert.Equal(0, c.ExecuteScalar<long>("SELECT COUNT(*) - COUNT(DISTINCT version) FROM schema_version"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void ABackupCutShort_NeverCountsAsABackup_AndIsRemovedNextTime()
    {
        var root = Path.Combine(Path.GetTempPath(), "mailvault-tests", Guid.NewGuid().ToString("N"));
        var backups = Path.Combine(root, StateDatabase.BackupFolder);
        Directory.CreateDirectory(backups);
        try
        {
            var db = new StateDatabase(Path.Combine(root, StateDatabase.FileName));
            db.Migrate(7);
            // A server stopped while copying (the client disconnected) left half a copy behind.
            var leftover = Path.Combine(backups, "mailvault_state_before-v18_20260101_000000.db" + StateDatabase.PartialSuffix);
            File.WriteAllBytes(leftover, new byte[4096]);
            File.WriteAllBytes(leftover + "-journal", new byte[512]);
            // abandoned long ago (a fresh .partial may belong to another process upgrading right now, so it is left alone)
            File.SetLastWriteTimeUtc(leftover, DateTime.UtcNow.AddHours(-2));
            File.SetLastWriteTimeUtc(leftover + "-journal", DateTime.UtcNow.AddHours(-2));

            db.Migrate();

            Assert.False(File.Exists(leftover));
            Assert.False(File.Exists(leftover + "-journal"));
            var files = Directory.GetFiles(backups);
            var backup = Assert.Single(files);
            Assert.EndsWith(".db", backup);
            using var c = new SqliteConnection($"Data Source={backup};Mode=ReadOnly;Pooling=False");
            c.Open();
            Assert.Equal(7, c.ExecuteScalar<long>("SELECT MAX(version) FROM schema_version"));   // complete copy of the old schema
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class Recorder(IProgress<string> inner, List<string> seen) : IProgress<string>
    {
        public void Report(string value)
        {
            lock (seen) seen.Add(value);
            inner.Report(value);
        }
    }
}
