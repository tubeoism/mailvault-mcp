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

/// <summary>SourcesInside: a source .pst (or source folder) lies inside the workspace, so the old folder may not be deleted.
/// InUse: another program (an AI tool running the MCP server, another app window) still has the database open.
/// Links: the workspace holds a junction or symbolic link; what it points to is not part of the workspace.</summary>
public enum WorkspaceMoveError { SameFolder, Nested, NotEmpty, SourcesInside, InUse, Links }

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
    /// <summary>
    /// Throws <see cref="WorkspaceMoveException"/> (or <see cref="InvalidOperationException"/> for a source folder) when
    /// <paramref name="to"/> cannot receive the workspace. <paramref name="sourcePaths"/> are the listed and scanned source
    /// files and folders: a Move is refused when one of them lies inside the current workspace (deleting the old folder
    /// would delete it).
    /// </summary>
    public static void Validate(string from, string to, IEnumerable<string> protectedSourceFolders, WorkspaceMoveMode mode,
        IEnumerable<string>? sourcePaths = null)
    {
        var src = Path.GetFullPath(from);
        var dst = Path.GetFullPath(to);
        foreach (var s in protectedSourceFolders) WorkspaceGuard.EnsureOutsideSource(dst, s);
        if (mode == WorkspaceMoveMode.OpenOnly) return;
        // As written and once links are followed: a junction to the workspace (or to a folder in or above it) is the workspace.
        var (realSrc, realDst) = (WorkspaceGuard.RealPath(src), WorkspaceGuard.RealPath(dst));
        static bool Same(string a, string b) => WorkspaceGuard.IsInside(a, b) && WorkspaceGuard.IsInside(b, a);
        if (Same(src, dst) || Same(realSrc, realDst))
            throw new WorkspaceMoveException(WorkspaceMoveError.SameFolder, "The new folder is the current workspace.");
        if (WorkspaceGuard.IsInside(dst, src) || WorkspaceGuard.IsInside(src, dst) || WorkspaceGuard.IsInside(realDst, realSrc) || WorkspaceGuard.IsInside(realSrc, realDst))
            throw new WorkspaceMoveException(WorkspaceMoveError.Nested, "The new folder must not be inside the current workspace (or contain it).");
        if (Directory.Exists(dst) && Directory.EnumerateFileSystemEntries(dst).Any())
            throw new WorkspaceMoveException(WorkspaceMoveError.NotEmpty, "The new folder must be empty.");
        if (mode == WorkspaceMoveMode.Move && (sourcePaths ?? []).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p)
                && (WorkspaceGuard.IsInside(p, src) || WorkspaceGuard.IsInside(WorkspaceGuard.RealPath(p), realSrc))) is { } inside)
            throw new WorkspaceMoveException(WorkspaceMoveError.SourcesInside,
                $"The source '{inside}' is inside the current workspace; moving would delete it. Copy instead, or move the source out first.");
    }

    /// <summary>Copies (and for <see cref="WorkspaceMoveMode.Move"/> then deletes) the workspace. Validates first.</summary>
    public static WorkspaceMoveResult Transfer(string from, string to, WorkspaceMoveMode mode, IEnumerable<string> protectedSourceFolders,
        IProgress<WorkspaceMoveProgress>? progress = null, CancellationToken ct = default, IEnumerable<string>? sourcePaths = null)
    {
        Validate(from, to, protectedSourceFolders, mode, sourcePaths);
        if (mode == WorkspaceMoveMode.OpenOnly) return new WorkspaceMoveResult(0, 0, false);
        var src = Path.GetFullPath(from);
        var dst = Path.GetFullPath(to);

        // Fold the WAL into the main file and release pooled handles, so the database is one consistent file.
        var db = Path.Combine(src, Data.StateDatabase.FileName);
        SqliteConnection.ClearAllPools();
        if (InUse(src)) throw new WorkspaceMoveException(WorkspaceMoveError.InUse,
            "Another program still has the workspace database open (an AI tool running mailvault-mcp?). Close it and try again.");
        if (File.Exists(db)) Checkpoint(db);
        SqliteConnection.ClearAllPools();

        var (allFiles, folders) = Tree(src);
        var files = allFiles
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
            foreach (var d in folders)
                Directory.CreateDirectory(Path.Combine(dst, Path.GetRelativePath(src, d)));
        }
        catch
        {
            // Leave nothing half-copied behind: the destination was empty before.
            TryDelete(dst);
            throw;
        }

        if (mode == WorkspaceMoveMode.Copy) return new WorkspaceMoveResult(files.Count, total, false);
        // Something opened the database while copying: keep the old folder whole rather than delete half of it.
        if (InUse(src)) return new WorkspaceMoveResult(files.Count, total, true, "The old database is in use by another program.");
        try
        {
            // The caller still holds the workspace lock: delete everything else; RemoveLeftover clears the lock file later.
            var (left, leftFolders) = Tree(src);
            foreach (var f in left)
                if (!IsLockFile(src, f)) File.Delete(f);
            foreach (var d in leftFolders.OrderByDescending(d => d.Length))
                Directory.Delete(d);
            RemoveLeftover(src);
            return new WorkspaceMoveResult(files.Count, total, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WorkspaceMoveException)
        {
            return new WorkspaceMoveResult(files.Count, total, true, ex.Message);
        }
    }

    /// <summary>
    /// Every file and folder below <paramref name="root"/>. Throws when one is a junction or symbolic link: following it would
    /// copy, and for a move delete, files outside the workspace (possibly the source .pst files). Folders that cannot be read
    /// throw too, so nothing is left out silently.
    /// </summary>
    private static (List<string> Files, List<string> Folders) Tree(string root)
    {
        var files = new List<string>();
        var folders = new List<string>();
        var todo = new Stack<string>([root]);
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
        while (todo.TryPop(out var folder))
            foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", options))
            {
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint) && entry.LinkTarget is { } target)
                    throw new WorkspaceMoveException(WorkspaceMoveError.Links,
                        $"'{entry.FullName}' is a link to '{target}', outside the workspace. Remove the link first.");
                if (entry is DirectoryInfo) { folders.Add(entry.FullName); todo.Push(entry.FullName); }
                else files.Add(entry.FullName);
            }
        return (files, folders);
    }

    /// <summary>Deletes an emptied old workspace folder (only its lock file may be left). Call once the lock is released.</summary>
    public static void RemoveLeftover(string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return;
            var left = Directory.EnumerateFileSystemEntries(folder).ToList();
            if (left.Count == 1 && IsLockFile(folder, left[0])) File.Delete(left[0]);
            if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static bool IsLockFile(string root, string path) =>
        string.Equals(Path.GetRelativePath(root, path), WorkspaceLock.FileName, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when another handle (another process, typically an MCP server) holds the database or its WAL files.</summary>
    internal static bool InUse(string workspaceRoot)
    {
        foreach (var name in new[] { Data.StateDatabase.FileName, Data.StateDatabase.FileName + "-wal", Data.StateDatabase.FileName + "-shm" })
        {
            var path = Path.Combine(workspaceRoot, name);
            if (!File.Exists(path)) continue;
            try { using var _ = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { return true; }
            catch (UnauthorizedAccessException) { return true; }
        }
        return false;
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
