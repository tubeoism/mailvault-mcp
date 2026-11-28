using System.Diagnostics;
using System.Text;

namespace MailVault.Core;

/// <summary>Raised when another process (desktop app or CLI) is already running a write job on the same workspace.</summary>
public sealed class WorkspaceBusyException(string holder)
    : InvalidOperationException($"Workspace đang được dùng bởi phiên khác / Workspace is in use by another session: {holder}")
{
    public string Holder { get; } = holder;
}

/// <summary>
/// Cross-process, exclusive lock for long write jobs (scan, reclassify, AI analysis, export, purge) on one workspace.
/// Two sessions writing the same SQLite file at once made each other time out ("database is locked"); this turns that
/// into an immediate, explained refusal. The lock is an OS file handle, so it is released even if the process dies.
/// Short writes (review overrides, MCP submit) do not need it — they rely on SQLite's busy handling.
/// </summary>
public sealed class WorkspaceLock : IDisposable
{
    public const string FileName = ".mailvault.lock";
    private FileStream? _stream;

    private WorkspaceLock(FileStream stream) => _stream = stream;

    public static WorkspaceLock Acquire(Workspace workspace, string job)
    {
        Directory.CreateDirectory(workspace.Root);
        var path = Path.Combine(workspace.Root, FileName);
        FileStream stream;
        try
        {
            stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 4096, FileOptions.None);
        }
        catch (IOException)
        {
            throw new WorkspaceBusyException(ReadHolder(path));
        }
        var info = $"{job} — {Process.GetCurrentProcess().ProcessName} (PID {Environment.ProcessId}) since {DateTime.Now:yyyy-MM-dd HH:mm:ss}";
        var bytes = Encoding.UTF8.GetBytes(info);
        stream.SetLength(0);
        stream.Write(bytes);
        stream.Flush();
        return new WorkspaceLock(stream);
    }

    /// <summary>The job holding the lock right now, or null when no write job runs on this workspace.</summary>
    public static string? CurrentHolder(Workspace workspace)
    {
        var path = Path.Combine(workspace.Root, FileName);
        if (!File.Exists(path)) return null;
        try
        {
            // A holder keeps write access, so a read that denies writers fails exactly while a job runs.
            using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return null;
        }
        catch (IOException) { return ReadHolder(path); }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static string ReadHolder(string path)
    {
        try
        {
            using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var r = new StreamReader(s, Encoding.UTF8);
            var text = r.ReadToEnd().Trim();
            return text.Length > 0 ? text : "unknown";
        }
        catch (IOException) { return "unknown"; }
    }

    public void Dispose()
    {
        _stream?.Dispose();
        _stream = null;
    }
}
