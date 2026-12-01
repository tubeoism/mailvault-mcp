using System.Collections.Concurrent;
using MailVault.Core.Data;
using MailVault.Core.Ingestion;

namespace MailVault.Core.Agent;

public enum JobStatus { Running, Succeeded, Failed, Cancelled }

/// <summary>A long workspace operation (scan, reclassify, verify, export…) run in the background of the MCP server.</summary>
public sealed class JobInfo
{
    public required string Id { get; init; }
    public required string Kind { get; init; }
    public JobStatus Status { get; internal set; } = JobStatus.Running;
    public string Stage { get; internal set; } = "";
    public string Detail { get; internal set; } = "";
    public long Done { get; internal set; }
    public long Total { get; internal set; }
    public DateTime StartedUtc { get; } = DateTime.UtcNow;
    public DateTime? FinishedUtc { get; internal set; }
    public object? Result { get; internal set; }
    public string? Error { get; internal set; }
    internal CancellationTokenSource Cts { get; } = new();
    /// <summary>Set when the job ends: waiters wake at once instead of polling.</summary>
    internal ManualResetEventSlim Finished { get; } = new();
}

/// <summary>
/// Runs one write job at a time, holding the workspace lock for its whole duration (so the desktop app or another CLI
/// session cannot write concurrently); the lock is taken before the job starts, so "busy" is reported at once.
/// The last <see cref="History"/> jobs are kept in memory for <c>get_job</c>/<c>list_jobs</c>.
/// </summary>
public sealed class JobManager(Workspace workspace)
{
    public const int History = 20;
    private readonly ConcurrentDictionary<string, JobInfo> _jobs = new();
    private readonly Lock _gate = new();
    private int _seq;

    public JobInfo? Running => _jobs.Values.FirstOrDefault(j => j.Status == JobStatus.Running);

    /// <summary>Starts <paramref name="work"/>; throws <see cref="WorkspaceBusyException"/> or <see cref="InvalidOperationException"/> when it cannot.</summary>
    public JobInfo Start(string kind, Func<IProgress<PipelineProgress>, CancellationToken, object?> work)
    {
        JobInfo job;
        WorkspaceLock lck;
        lock (_gate)
        {
            if (Running is { } r) throw new InvalidOperationException($"Job {r.Id} ({r.Kind}) is still running; wait for it or cancel it.");
            lck = WorkspaceLock.Acquire(workspace, "mcp: " + kind);
            job = new JobInfo { Id = $"{kind}-{Interlocked.Increment(ref _seq)}", Kind = kind };
            _jobs[job.Id] = job;
            Trim();
        }
        var progress = new SyncProgress(p =>
        {
            job.Stage = p.Stage; job.Detail = p.Detail; job.Done = p.Done; job.Total = p.Total;
        });
        _ = Task.Run(() =>
        {
            try
            {
                using (var perf = Diagnostics.Perf.Measure("Job." + kind))
                {
                    job.Result = work(progress, job.Cts.Token);
                    perf.Note(job.Id);
                }
                job.Status = JobStatus.Succeeded;
            }
            catch (OperationCanceledException) { job.Status = JobStatus.Cancelled; }
            catch (Exception ex)
            {
                job.Error = ex.Message;
                job.Status = JobStatus.Failed;
                workspace.Log("mcp", $"job {job.Id} failed: {ex}");
            }
            finally
            {
                job.FinishedUtc = DateTime.UtcNow;
                lck.Dispose();
                job.Finished.Set();
                if (File.Exists(workspace.DatabasePath)) new Data.StateDatabase(workspace.DatabasePath).CheckpointPassive();
            }
        });
        return job;
    }

    public JobInfo? Get(string id) => _jobs.GetValueOrDefault(id);

    public IReadOnlyList<JobInfo> List() => _jobs.Values.OrderByDescending(j => j.StartedUtc).ToList();

    public bool Cancel(string id)
    {
        if (!_jobs.TryGetValue(id, out var j) || j.Status != JobStatus.Running) return false;
        try { j.Cts.Cancel(); } catch (ObjectDisposedException) { return false; }
        return true;
    }

    /// <summary>Blocks until the job ends or <paramref name="timeout"/> passes (tests, the CLI and get_job waitSeconds).</summary>
    public JobInfo Wait(string id, TimeSpan timeout, CancellationToken ct = default)
    {
        var job = Get(id) ?? throw new ArgumentException($"Job {id} not found.");
        if (job.Status == JobStatus.Running)
            WaitHandle.WaitAny([job.Finished.WaitHandle, ct.WaitHandle], timeout);
        return job;
    }

    private void Trim()
    {
        foreach (var old in _jobs.Values.Where(j => j.Status != JobStatus.Running).OrderByDescending(j => j.StartedUtc).Skip(History))
            if (_jobs.TryRemove(old.Id, out var gone)) { gone.Cts.Dispose(); gone.Finished.Dispose(); }
    }

    /// <summary>IProgress that reports synchronously (Progress&lt;T&gt; posts to a sync context the MCP host does not have).</summary>
    private sealed class SyncProgress(Action<PipelineProgress> report) : IProgress<PipelineProgress>
    {
        public void Report(PipelineProgress value) => report(value);
    }
}
