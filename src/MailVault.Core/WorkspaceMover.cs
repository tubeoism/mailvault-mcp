using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace MailVault.Core;

/// <summary>What to do with the data when the user switches to another workspace folder.</summary>
public enum WorkspaceMoveMode
{
    /// <summary>Copy everything to the new folder, verify it, then delete the old folder.</summary>
    Move,
    /// <summary>Copy everything to the new folder and verify it; the old folder is kept.</summary>
    Copy,
    /// <summary>Just open (or create) the new folder; nothing is copied.</summary>
    OpenOnly,
}

public enum WorkspaceMoveError { SameFolder, Nested, NotEmpty }

/// <summary>The chosen folder cannot receive the workspace (see <see cref="Reason"/>).</summary>
public sealed class WorkspaceMoveException(WorkspaceMoveError reason, string message) : InvalidOperationException(message)
{
    public WorkspaceMoveError Reason { get; } = reason;
}

public sealed record WorkspaceMoveProgress(long FilesDone, long FilesTotal, long BytesDone, long BytesTotal);

/// <param name="OldFolderKept">True after a Move when the old folder could not be deleted (a file was still in use).</param>
public sealed record WorkspaceMoveResult(long Files, long Bytes, bool OldFolderKept, string? Note = null);

/// <summary>
/// Moves or copies a whole workspace (state DB, <c>.eml</c> store, Output, logs) to another folder. Every file is copied with
/// its SHA-256 computed on the way and the copy is read back and compared before anything is deleted, so the evidence
/// fingerprints in <c>emails.eml_sha256</c> stay valid. The caller must hold the <see cref="WorkspaceLock"/> of the source
/// (no job may write while it runs) and must not keep the database open.
/// </summary>
public static class WorkspaceMover
{
    /// <summary>Throws <see cref="WorkspaceMoveException"/> (or <see cref="InvalidOperationException"/> for a source folder) when <paramref name="to"/> cannot receive the workspace.</summary>
    public static void Validate(string from, string to, IEnumerable<string> protectedSourceFolders, WorkspaceMoveMode mode)
    {
        var src = Path.GetFullPath(from);
        var dst = Path.GetFullPath(to);
        foreach (var s in protectedSourceFolders) WorkspaceGuard.EnsureOutsideSource(dst, s);
        if (mode == WorkspaceMoveMode.OpenOnly) return;
        if (string.Equals(src.TrimEnd('\\', '/'), dst.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
            throw new WorkspaceMoveException(WorkspaceMoveError.SameFolder, "The new folder is the current workspace.");
        if (WorkspaceGuard.IsInside(dst, src) || WorkspaceGuard.IsInside(src, dst))
            throw new WorkspaceMoveException(WorkspaceMoveError.Nested, "The new folder must not be inside the current workspace (or contain it).");
        if (Directory.Exists(dst) && Directory.EnumerateFileSystemEntries(dst).Any())
            throw new WorkspaceMoveException(WorkspaceMoveError.NotEmpty, "The new folder must be empty.");
    }

    /// <summary>Copies (and for <see cref="WorkspaceMoveMode.Move"/> then deletes) the workspace. Validates first.</summary>
    public static WorkspaceMoveResult Transfer(string from, string to, WorkspaceMoveMode mode, IEnumerable<string> protectedSourceFolders,
        IProgress<WorkspaceMoveProgress>? progress = null, CancellationToken ct = default)
    {
        Validate(from, to, protectedSourceFolders, mode);
        if (mode == WorkspaceMoveMode.OpenOnly) return new WorkspaceMoveResult(0, 0, false);
        var src = Path.GetFullPath(from);
        var dst = Path.GetFullPath(to);

        // Fold the WAL into the main file and release pooled handles, so the database is one consistent file.
        var db = Path.Combine(src, Data.StateDatabase.FileName);
        if (File.Exists(db)) Checkpoint(db);
        SqliteConnection.ClearAllPools();

        var files = Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories)
            .Where(f => !string.Equals(Path.GetFileName(f), WorkspaceLock.FileName, StringComparison.OrdinalIgnoreCase))
            .Select(f => new FileInfo(f))
            .ToList();
        long total = files.Sum(f => f.Length), done = 0;
        Directory.CreateDirectory(dst);
        var copied = new List<string>();
        try
        {
            for (int i = 0; i < files.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var f = files[i];
                var target = Path.Combine(dst, Path.GetRelativePath(src, f.FullName));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                var hash = CopyWithHash(f.FullName, target, ct);
                copied.Add(target);
                File.SetLastWriteTimeUtc(target, f.LastWriteTimeUtc);
                if (!HashFile(target).AsSpan().SequenceEqual(hash))
                    throw new IOException($"Copy check failed for {Path.GetRelativePath(src, f.FullName)}.");
                done += f.Length;
                progress?.Report(new WorkspaceMoveProgress(i + 1, files.Count, done, total));
            }
            // Empty folders (store/, logs/) are part of the layout too.
            foreach (var d in Directory.EnumerateDirectories(src, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(dst, Path.GetRelativePath(src, d)));
        }
        catch
        {
            // Leave nothing half-copied behind: the destination was empty before.
            TryDelete(dst);
            throw;
        }

        if (mode == WorkspaceMoveMode.Copy) return new WorkspaceMoveResult(files.Count, total, false);
        try
        {
            Directory.Delete(src, recursive: true);
            return new WorkspaceMoveResult(files.Count, total, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new WorkspaceMoveResult(files.Count, total, true, ex.Message);
        }
    }

    private static void Checkpoint(string dbPath)
    {
        var cs = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString();
        using var c = new SqliteConnection(cs);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        cmd.ExecuteNonQuery();
    }

    private static byte[] CopyWithHash(string source, string target, CancellationToken ct)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20))
        using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20))
        {
            var buffer = new byte[1 << 20];
            int n;
            while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                sha.AppendData(buffer, 0, n);
                output.Write(buffer, 0, n);
            }
            output.Flush(flushToDisk: true);
        }
        return sha.GetHashAndReset();
    }

    private static byte[] HashFile(string path)
    {
        using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        return SHA256.HashData(s);
    }

    private static void TryDelete(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
