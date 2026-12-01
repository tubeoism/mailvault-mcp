using Microsoft.Data.Sqlite;

namespace MailVault.Core.Data;

/// <summary>
/// Puts a database backup (backups\mailvault_state_*.db, written before every upgrade and purge) back in place of the
/// workspace database. The current database is backed up first, so a restore can itself be undone. Needs the workspace
/// lock and no other program holding the database open (close the desktop app and the AI tools first).
/// </summary>
public static class WorkspaceRestore
{
    public sealed record Result(string Restored, string PreviousSavedAs);

    public static Result Restore(Workspace workspace, string backupPath)
    {
        var backup = Path.GetFullPath(backupPath);
        if (!File.Exists(backup)) throw new ArgumentException($"Backup '{backup}' not found.");
        if (string.Equals(backup, Path.GetFullPath(workspace.DatabasePath), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("That is the workspace database itself, not a backup.");
        Check(backup);

        using var lck = WorkspaceLock.Acquire(workspace, "restore");
        var db = workspace.DatabasePath;
        string previous = "";
        if (File.Exists(db))
        {
            EnsureNotInUse(db);
            previous = new StateDatabase(db).Backup("before-restore");
            SqliteConnection.ClearAllPools();
        }
        foreach (var side in new[] { db + "-wal", db + "-shm" })
            if (File.Exists(side)) File.Delete(side);
        File.Copy(backup, db, overwrite: true);
        return new Result(backup, previous);
    }

    /// <summary>The file must be a complete, uncorrupted Mail Vault database.</summary>
    private static void Check(string file)
    {
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name IN ('emails','threads','assessments')";
        if (Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 3)
            throw new ArgumentException($"'{file}' is not a Mail Vault database.");
        cmd.CommandText = "PRAGMA quick_check";
        var verdict = cmd.ExecuteScalar() as string;
        if (verdict != "ok") throw new ArgumentException($"'{file}' is damaged ({verdict}); choose another backup.");
    }

    private static void EnsureNotInUse(string db)
    {
        SqliteConnection.ClearAllPools();
        try { using var _ = new FileStream(db, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException)
        {
            throw new InvalidOperationException("The workspace database is open in another program: close Mail Vault and the AI tools that use it, then restore again.");
        }
    }
}
