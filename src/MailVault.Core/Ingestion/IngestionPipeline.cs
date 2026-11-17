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
    public int MaxParallelSources { get; init; } = 2;

    public async Task IngestAsync(IReadOnlyList<string> sourcePaths, IProgress<PipelineProgress>? progress,
        PauseToken? pause, CancellationToken ct)
    {
        workspace.EnsureCreated();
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
            var doneFolders = repo.GetDoneFolders(sourceId);
            report(folders.Where(f => doneFolders.Contains(f.Path)).Sum(f => (long)f.ItemCount), sourceTotal, name);

            foreach (var folder in folders)
            {
                if (doneFolders.Contains(folder.Path)) continue;
                var already = repo.GetIngestedKeys(sourceId, folder.Path);
                report(already.Count, 0, $"{name} › {folder.Path}");

                var batch = new List<Repository.IngestItem>(BatchSize);
                int skipped = 0, errors = 0, count = already.Count;

                void Flush()
                {
                    if (batch.Count == 0 && skipped == 0 && errors == 0) return;
                    repo.IngestBatch(sourceId, batch, skipped, errors);
                    report(batch.Count + skipped + errors, 0, $"{name} › {folder.Path}");
                    batch.Clear(); skipped = 0; errors = 0;
                }

                foreach (var r in src.ReadFolder(folder, already, ct))
                {
                    pause?.WaitIfPaused(ct);
                    ct.ThrowIfCancellationRequested();
                    count++;
                    if (r.Skipped) { skipped++; }
                    else if (r.Error is not null || r.Envelope is null)
                    {
                        errors++;
                        workspace.Log("ingest", $"[{name}] {r.Error}");
                    }
                    else
                    {
                        var env = r.Envelope;
                        var email = EmailFactory.Create(env.Message);
                        batch.Add(new Repository.IngestItem(email, r.SourceKey, folder.Path, rel => WriteEml(env, rel, name)));
                    }
                    if (batch.Count + skipped + errors >= BatchSize) Flush();
                }
                Flush();
                repo.MarkFolderDone(sourceId, folder.Path, count);
            }
            repo.SetSourceStatus(sourceId, "done");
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

    private void WriteEml(SourceEnvelope env, string relativePath, string sourceName)
    {
        var full = workspace.Resolve(relativePath);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            var tmp = full + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                env.WriteEml(fs);
            File.Move(tmp, full, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or FormatException)
        {
            workspace.Log("ingest", $"[{sourceName}] .eml write failed for {env.Message.SourceKey}: {ex.Message}");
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

    public void Classify(IProgress<PipelineProgress>? progress, CancellationToken ct)
    {
        var classifier = new ThreadClassifier(repo.LoadRules());
        var ids = repo.GetThreadIds();
        var results = new List<(long, ClassificationResult)>(1000);
        int n = 0;
        using var c = repo.Db.Open();
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            var emails = repo.GetThreadEmails(id, c);
            var input = new ClassificationInput(
                emails.SelectMany(e => e.ParticipantAddresses()).ToHashSet(StringComparer.OrdinalIgnoreCase),
                string.Join("\n", emails.Select(e => e.Subject).Distinct()),
                Text.TextNormalizer.Truncate(string.Join("\n", emails.Select(e => e.BodyDelta)), 20_000),
                emails.Select(e => e.FolderPath).ToHashSet());
            results.Add((id, classifier.Classify(input)));
            if (results.Count >= 1000)
            {
                repo.UpdateClassifications(results);
                results.Clear();
            }
            if (++n % 500 == 0) progress?.Report(new PipelineProgress("classify", "Đang phân nhóm…", n, ids.Count));
        }
        repo.UpdateClassifications(results);
        progress?.Report(new PipelineProgress("classify", "Hoàn tất phân nhóm", ids.Count, ids.Count));
        repo.Db.Checkpoint();   // threading/classification rewrite many rows; keep the WAL small for the next open
    }
}
