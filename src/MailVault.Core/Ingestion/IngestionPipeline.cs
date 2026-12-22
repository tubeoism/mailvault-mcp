using MailVault.Core.Classification;
using MailVault.Core.Data;
using MailVault.Core.Domain;
using MailVault.Core.Threading;

namespace MailVault.Core.Ingestion;

public sealed record PipelineProgress(string Stage, string Detail, long Done, long Total);

/// <summary>Cooperative pause switch shared between UI and background work.</summary>
public sealed class PauseToken
{
    private volatile TaskCompletionSource? _gate;
    public bool IsPaused => _gate is not null;
    public void Pause() => _gate ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    public void Resume() { var g = _gate; _gate = null; g?.TrySetResult(); }
    public void WaitIfPaused(CancellationToken ct)
    {
        var g = _gate;
        if (g is null) return;
        g.Task.Wait(ct);
    }
}

/// <summary>
/// Stage 1 (ingest → dedup → .eml store) followed by threading and Stage 2 classification.
/// Crash-safe: work is committed in small batches; completed folders and ingested node keys are skipped on resume.
/// </summary>
public sealed class IngestionPipeline(Repository repo, Workspace workspace, IMailSourceFactory factory)
{
    public int BatchSize { get; init; } = 200;
    /// <summary>A batch is also written once the messages it holds in memory reach this size (large mbox messages).</summary>
    public long MaxBatchBytes { get; init; } = 64L * 1024 * 1024;
    public int MaxParallelSources { get; init; } = 2;

    public async Task IngestAsync(IReadOnlyList<string> sourcePaths, IProgress<PipelineProgress>? progress,
        PauseToken? pause, CancellationToken ct)
    {
        workspace.EnsureCreated();
        StagedEml.CleanUp(workspace);
        repo.ResetInterruptedSources();   // callers hold the WorkspaceLock, so nothing else is ingesting
        long total = 0, done = 0;
        var paths = sourcePaths.Where(factory.CanOpen).ToList();
        var ids = paths.ToDictionary(p => p, p =>
        {
            var fi = new FileInfo(p);
            return repo.UpsertSource(fi.FullName, fi.Length, fi.LastWriteTimeUtc);
        });
        var states = repo.GetSources().ToDictionary(s => s.Id);
        var todo = paths.Where(p => states[ids[p]].Status != "done").ToList();

        await Parallel.ForEachAsync(todo, new ParallelOptions { MaxDegreeOfParallelism = MaxParallelSources, CancellationToken = ct },
            (path, token) =>
            {
                IngestSource(path, ids[path], token, pause, (n, t, detail) =>
                {
                    if (t > 0) Interlocked.Add(ref total, t);
                    var d = Interlocked.Add(ref done, n);
                    progress?.Report(new PipelineProgress("ingest", detail, d, Interlocked.Read(ref total)));
                });
                return ValueTask.CompletedTask;
            });
    }

    private void IngestSource(string path, long sourceId, CancellationToken ct, PauseToken? pause, Action<long, long, string> report)
    {
        var name = Path.GetFileName(path);
        repo.SetSourceStatus(sourceId, "running");
        try
        {
            using var src = factory.Open(path);
            var folders = src.GetFolders();
            var sourceTotal = folders.Sum(f => (long)f.ItemCount);
            repo.SetSourceTotal(sourceId, sourceTotal);
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var f in folders) counts[f.Path] = counts.GetValueOrDefault(f.Path) + f.ItemCount;
            var doneFolders = repo.GetDoneFolders(sourceId, counts);
            report(folders.Where(f => doneFolders.Contains(f.Path)).Sum(f => (long)f.ItemCount), sourceTotal, name);

            bool complete = true;
            // Folders of one source can share a path: they are recorded as one, closed after the last with their total.
            var open = folders.GroupBy(f => f.Path, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            var folderErrors = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var folder in folders)
            {
                if (doneFolders.Contains(folder.Path)) continue;
                var already = repo.GetIngestedKeys(sourceId, folder.Path);
                report(Math.Min(already.Count, folder.ItemCount), 0, $"{name} › {folder.Path}");

                var batch = new List<Repository.IngestItem>(BatchSize);
                var skipped = new List<Repository.SkippedItem>();
                var errors = new List<Repository.FailedItem>();
                long heldBytes = 0;

                void Flush()
                {
                    if (batch.Count == 0 && skipped.Count == 0 && errors.Count == 0) return;
                    repo.IngestBatch(sourceId, folder.Path, batch, skipped, errors);
                    report(batch.Count + skipped.Count + errors.Count, 0, $"{name} › {folder.Path}");
                    batch.Clear(); skipped.Clear(); errors.Clear();
                    heldBytes = 0;
                }

                foreach (var r in src.ReadFolder(folder, already, ct))
                {
                    pause?.WaitIfPaused(ct);
                    ct.ThrowIfCancellationRequested();
                    if (r.FolderError)
                    {
                        // The folder could not be listed: nothing in it was seen. Never mark it done.
                        var folderError = r.Error ?? "folder could not be read";
                        folderErrors[folder.Path] = folderError;
                        workspace.Log("ingest", $"[{name}] FOLDER {folder.Path}: {folderError}");
                        continue;
                    }
                    if (r.Skipped) skipped.Add(new Repository.SkippedItem(r.SourceKey, r.MessageClass));
                    else if (r.Error is not null || r.Envelope is null)
                    {
                        var error = r.Error ?? "message could not be read";
                        errors.Add(new Repository.FailedItem(r.SourceKey, error));
                        workspace.Log("ingest", $"[{name}] {error}");
                    }
                    else
                    {
                        var env = r.Envelope;
                        var email = EmailFactory.Create(env.Message);
                        batch.Add(new Repository.IngestItem(email, r.SourceKey, folder.Path, () => StageEml(env, name)));
                        heldBytes += env.HeldBytes;
                    }
                    if (batch.Count + skipped.Count + errors.Count >= BatchSize || heldBytes >= MaxBatchBytes) Flush();
                }
                Flush();
                if (--open[folder.Path] > 0) continue;
                if (repo.FinishFolder(sourceId, folder.Path, counts[folder.Path], folderErrors.GetValueOrDefault(folder.Path)) != "done") complete = false;
            }
            repo.RefreshSourceCounters(sourceId);
            repo.SetSourceStatus(sourceId, complete ? "done" : "partial",
                complete ? null : "Một số thư mục/email chưa đọc được — xem báo cáo đối chiếu; quét lại sẽ thử lại phần này.");
        }
        catch (OperationCanceledException)
        {
            repo.SetSourceStatus(sourceId, "pending");
            throw;
        }
        catch (IOException ex) when (IsLockViolation(ex))
        {
            workspace.Log("ingest", $"[{name}] LOCKED: {ex.Message}");
            repo.SetSourceStatus(sourceId, "failed", LockedMessage);
        }
        catch (Exception ex)
        {
            workspace.Log("ingest", $"[{name}] FAILED: {ex}");
            repo.SetSourceStatus(sourceId, "failed", ex.Message);
        }
    }

    public const string LockedMessage =
        "File đang được Outlook (hoặc chương trình khác) mở và khóa. Hãy đóng Outlook hoặc gỡ file PST khỏi Outlook (File › Account Settings › Data Files › Remove) rồi quét lại.";

    // ERROR_SHARING_VIOLATION (32) / ERROR_LOCK_VIOLATION (33)
    internal static bool IsLockViolation(IOException ex) => (ex.HResult & 0xFFFF) is 32 or 33;

    /// <summary>Writes the .eml to a temporary file with its byte fingerprint; null (and a log line) when it could not be written.</summary>
    private StagedEml? StageEml(SourceEnvelope env, string sourceName)
    {
        // unique per write: two sources read in parallel can hold the same email at the same time
        var tmp = Path.Combine(StagedEml.Folder(workspace), $"{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(tmp)!);
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                env.WriteEml(fs);
            return new StagedEml(tmp, Evidence.EmlFingerprint.Of(tmp), workspace);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or FormatException
                                   or NotSupportedException or ArgumentException)
        {
            workspace.Log("ingest", $"[{sourceName}] .eml write failed for {env.Message.SourceKey}: {ex.Message}");
            try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return null;
        }
    }

    // ------------------------------------------------------------------ threading + classification
    public void BuildThreads(IProgress<PipelineProgress>? progress)
    {
        progress?.Report(new PipelineProgress("thread", "Đang dựng luồng hội thoại…", 0, 0));
        var filled = repo.BackfillSenderAddresses();
        if (filled > 0) workspace.Log("ingest", $"Backfilled {filled} sender address(es) from display names.");
        List<ThreadInput> inputs;
        using (var c = repo.Db.Open())
        {
            inputs = repo.StreamEmailHeaders(c).Select(e => new ThreadInput
            {
                Id = e.Id,
                MessageId = e.MessageId,
                InReplyTo = e.InReplyTo,
                References = e.References,
                ConversationRoot = e.ConversationRoot,
                Subject = e.Subject,
                NormalizedSubject = e.NormalizedSubject,
                SentUtc = e.SentUtc,
                Participants = e.ParticipantAddresses().ToHashSet(StringComparer.OrdinalIgnoreCase),
            }).ToList();
        }
        var map = ThreadBuilder.Build(inputs);
        repo.ApplyThreads(map);
        progress?.Report(new PipelineProgress("thread", $"{map.Values.Distinct().Count():N0} luồng", inputs.Count, inputs.Count));
    }

    /// <summary>Classifier input for a thread: participants, subjects, bodies (capped), folders and its period.</summary>
    public static ClassificationInput BuildInput(IReadOnlyList<EmailRecord> emails) => new(
        emails.SelectMany(e => e.ParticipantAddresses()).ToHashSet(StringComparer.OrdinalIgnoreCase),
        string.Join("\n", emails.Select(e => e.Subject).Distinct()),
        Text.TextNormalizer.Truncate(string.Join("\n", emails.Select(e => e.BodyDelta)), 20_000),
        emails.Select(e => e.FolderPath).ToHashSet(),
        emails.Min(e => e.SentUtc),
        emails.Max(e => e.SentUtc));

    public void Classify(IProgress<PipelineProgress>? progress, CancellationToken ct)
    {
        ClassifyThreads(repo, null, progress, ct);
        new Knowledge.ServiceLineService(repo).ApplyRules();   // keyword membership of the service lines follows the threads
        Analysis.RetentionRules.Apply(repo);                   // group/client/project rules follow the new classification
        repo.Db.Checkpoint();   // threading/classification rewrite many rows; keep the WAL small for the next open
    }

    /// <summary>Classifies the given threads (all when null) with the current rules; manual classifications win.</summary>
    public static int ClassifyThreads(Repository repo, IReadOnlyCollection<long>? threadIds, IProgress<PipelineProgress>? progress, CancellationToken ct)
    {
        var rules = repo.LoadRules();
        var classifier = new ThreadClassifier(rules);
        var overrides = repo.GetClassificationOverrides();
        var ids = threadIds ?? repo.GetThreadIds();
        var results = new List<(long, ClassificationResult)>(1000);
        int n = 0;
        using var c = repo.Db.Open();
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            if (overrides.TryGetValue(id, out var manual))
            {
                results.Add((id, Repository.ResolveOverride(rules, manual)));   // a manual classification always wins
            }
            else
            {
                var emails = repo.GetThreadEmailsForClassification(id, c);
                results.Add((id, classifier.Classify(BuildInput(emails))));
            }
            if (results.Count >= 1000)
            {
                repo.UpdateClassifications(results);
                results.Clear();
            }
            if (++n % 500 == 0) progress?.Report(new PipelineProgress("classify", "Đang phân nhóm…", n, ids.Count));
        }
        repo.UpdateClassifications(results);
        // Some threads only (e.g. a manual group cleared): their group/client/project rules follow at once.
        // A full run (threadIds null) goes through Classify, which re-applies every rule afterwards.
        if (threadIds is not null) Analysis.RetentionRules.Apply(repo, [.. threadIds]);
        progress?.Report(new PipelineProgress("classify", "Hoàn tất phân nhóm", ids.Count, ids.Count));
        return ids.Count;
    }
}
