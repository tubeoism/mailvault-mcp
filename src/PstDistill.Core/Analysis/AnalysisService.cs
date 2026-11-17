using System.Text.Json;
using Microsoft.Extensions.AI;
using PstDistill.Core.Data;
using PstDistill.Core.Domain;
using PstDistill.Core.Ingestion;

namespace PstDistill.Core.Analysis;

public interface IThreadAnalyzer
{
    string ModelLabel { get; }
    Task<(ThreadAnalysis Analysis, long? InputTokens, long? OutputTokens)> AnalyzeAsync(
        string systemPrompt, string userPrompt, CancellationToken ct);
}

/// <summary>Stage 3 analyzer over any <see cref="IChatClient"/> using JSON-schema structured output.</summary>
public sealed class ChatClientThreadAnalyzer(IChatClient client, AiProviderSettings settings) : IThreadAnalyzer
{
    public string ModelLabel => $"{settings.Provider}:{settings.Model}";

    public async Task<(ThreadAnalysis, long?, long?)> AnalyzeAsync(string systemPrompt, string userPrompt, CancellationToken ct)
    {
        var options = new ChatOptions { MaxOutputTokens = settings.MaxOutputTokens };
        if (settings.Provider == AiProvider.Claude) options.RawRepresentationFactory = _ => ClaudeRequestDefaults.Create(settings);

        List<ChatMessage> messages = [new(ChatRole.System, systemPrompt), new(ChatRole.User, userPrompt)];
        var response = await client.GetResponseAsync<ThreadAnalysis>(messages, options, useJsonSchemaResponseFormat: true, cancellationToken: ct);
        if (response.FinishReason == ChatFinishReason.ContentFilter)
            throw new AnalysisValidationException("Model declined the request (refusal).");
        if (!response.TryGetResult(out var result) || result is null)
            throw new AnalysisValidationException("Model output was not valid JSON for the schema: " + Text.TextNormalizer.Truncate(response.Text, 300));
        return (result, response.Usage?.InputTokenCount, response.Usage?.OutputTokenCount);
    }
}

/// <param name="StoppedReason">Set when the run stopped early because the provider quota/rate limit was exhausted.</param>
public sealed record AnalysisRunResult(int Succeeded, int Failed, string? StoppedReason = null)
{
    public bool StoppedByQuota => StoppedReason is not null;
}

/// <summary>
/// Shared thread-analysis workflow: build the prompt, claim/lease threads, validate and persist results.
/// Used by the desktop app (IChatClient providers) and by the MCP/CLI bridge (Claude for Teams).
/// </summary>
public sealed class AnalysisService(Repository repo)
{
    public static readonly TimeSpan DefaultLease = TimeSpan.FromMinutes(30);

    public int Threshold => int.TryParse(repo.GetSetting("ai.threshold"), out var t) && t is >= 1 and <= 5 ? t : 3;

    public (ThreadRecord Thread, IReadOnlyList<EmailRecord> Emails, string UserPrompt)? BuildPrompt(long threadId)
    {
        using var c = repo.Db.Open();
        var thread = repo.GetThread(threadId, c);
        if (thread is null) return null;
        var emails = repo.GetThreadEmails(threadId, c);
        return (thread, emails, AnalysisPrompt.BuildUserPrompt(thread, emails));
    }

    /// <summary>Validates and stores an analysis; returns ids the model skipped (stored as KEEP/3).</summary>
    public IReadOnlyList<long> Submit(long threadId, ThreadAnalysis analysis, string modelLabel, long? inTok = null, long? outTok = null)
    {
        var thread = repo.GetThread(threadId) ?? throw new AnalysisValidationException($"Thread {threadId} not found.");
        var ids = repo.GetThreadEmails(threadId).Select(e => e.Id).ToList();
        var v = AnalysisValidator.Validate(analysis, ids, Threshold, allowMissing: true);
        repo.SaveAnalysis(thread.Id, v.ProblemContext, v.ProfessionalExchangeJson, modelLabel, v.Assessments, inTok, outTok);
        return v.MissingEmailIds;
    }

    /// <summary>Waits applied when the provider reports rate limiting / overload before giving up on the run.</summary>
    public IReadOnlyList<TimeSpan> RateLimitBackoff { get; init; } =
        [TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(240)];

    private enum Outcome { Saved, Failed, QuotaExhausted }

    /// <summary>
    /// Analyses pending threads until none are left, the limit is reached, the user cancels, or the provider's quota /
    /// rate limit is exhausted. Every analysed thread is committed immediately; on quota exhaustion the in-flight threads
    /// are returned to the pending queue (not marked failed), so the next run continues where this one stopped.
    /// </summary>
    public async Task<AnalysisRunResult> RunAsync(IThreadAnalyzer analyzer, int maxParallel, ThreadGroup? group,
        IProgress<PipelineProgress>? progress, PauseToken? pause, CancellationToken ct, int? limit = null)
    {
        var owner = $"app-{Environment.ProcessId}";
        var system = AnalysisPrompt.BuildSystemPrompt(Threshold);
        int ok = 0, failed = 0, processed = 0;
        string? stopReason = null;
        var pendingAtStart = repo.GetPendingVolume(group).Threads;
        var target = limit is { } l ? Math.Min(l, pendingAtStart) : pendingAtStart;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);

        while (!stop.IsCancellationRequested && (limit is null || processed < limit))
        {
            pause?.WaitIfPaused(ct);
            var take = Math.Max(1, maxParallel * 2);
            if (limit is { } lim) take = Math.Min(take, lim - processed);
            var claimed = repo.ClaimThreads(take, owner, DefaultLease, group);
            if (claimed.Count == 0) break;
            try
            {
                await Parallel.ForEachAsync(claimed, new ParallelOptions { MaxDegreeOfParallelism = maxParallel, CancellationToken = stop.Token },
                    async (id, token) =>
                    {
                        pause?.WaitIfPaused(token);
                        var (outcome, reason) = await AnalyzeOneAsync(analyzer, system, id, token);
                        switch (outcome)
                        {
                            case Outcome.Saved: Interlocked.Increment(ref ok); break;
                            case Outcome.Failed: Interlocked.Increment(ref failed); break;
                            case Outcome.QuotaExhausted:
                                stopReason ??= reason;
                                await stop.CancelAsync();          // stop the whole run; leases are released below
                                return;
                        }
                        var n = Interlocked.Increment(ref processed);
                        progress?.Report(new PipelineProgress("analyze", $"Đã phân tích {ok:N0}, lỗi {failed:N0}", n, target));
                    });
            }
            catch (OperationCanceledException)
            {
                repo.ReleaseThreads(claimed);                  // only threads still leased (not saved/failed) go back to pending
                if (ct.IsCancellationRequested) throw;         // user cancel
            }
            if (stop.IsCancellationRequested && !ct.IsCancellationRequested) repo.ReleaseThreads(claimed);
        }
        return new AnalysisRunResult(ok, failed, stopReason);
    }

    private async Task<(Outcome, string?)> AnalyzeOneAsync(IThreadAnalyzer analyzer, string system, long threadId, CancellationToken ct)
    {
        var built = BuildPrompt(threadId);
        if (built is null) return (Outcome.Failed, null);
        Exception? last = null;
        int attempt = 0, rateLimitWaits = 0;
        while (attempt < 3)
        {
            attempt++;
            try
            {
                var (analysis, inTok, outTok) = await analyzer.AnalyzeAsync(system, built.Value.UserPrompt, ct);
                var ids = built.Value.Emails.Select(e => e.Id).ToList();
                // First attempts demand complete coverage; the last one accepts gaps (kept by default).
                var v = AnalysisValidator.Validate(analysis, ids, Threshold, allowMissing: attempt == 3);
                repo.SaveAnalysis(threadId, v.ProblemContext, v.ProfessionalExchangeJson, analyzer.ModelLabel, v.Assessments, inTok, outTok);
                return (Outcome.Saved, null);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (QuotaClassifier.IsHardQuota(ex))
            {
                repo.ReleaseThreads([threadId]);
                return (Outcome.QuotaExhausted, ex.Message);
            }
            catch (Exception ex) when (QuotaClassifier.IsRateLimit(ex))
            {
                if (rateLimitWaits >= RateLimitBackoff.Count)
                {
                    repo.ReleaseThreads([threadId]);
                    return (Outcome.QuotaExhausted, ex.Message);
                }
                attempt--;                                                   // rate limiting does not consume an attempt
                await Task.Delay(RateLimitBackoff[rateLimitWaits++], ct);
            }
            catch (Exception ex) when (ex is AnalysisValidationException or JsonException or HttpRequestException or InvalidOperationException
                                           || ex.GetType().Namespace?.StartsWith("Anthropic", StringComparison.Ordinal) == true
                                           || ex.GetType().Namespace?.StartsWith("OpenAI", StringComparison.Ordinal) == true
                                           || ex.GetType().Namespace?.StartsWith("System.ClientModel", StringComparison.Ordinal) == true)
            {
                last = ex;
                if (ex is AnalysisValidationException { Message: var m } && m.Contains("refusal", StringComparison.OrdinalIgnoreCase)) break;
                if (attempt < 3) await Task.Delay(TimeSpan.FromSeconds(Math.Pow(3, attempt)), ct);
            }
        }
        repo.MarkAnalysisFailed(threadId, last?.Message ?? "unknown error");
        return (Outcome.Failed, null);
    }

    public CostEstimate Estimate(AiProviderSettings s, ThreadGroup? group = null)
    {
        var (threads, emails, chars) = repo.GetPendingVolume(group);
        var systemTokens = AnalysisPrompt.EstimateTokens(AnalysisPrompt.SystemPrompt.Length) * threads;
        var input = AnalysisPrompt.EstimateTokens(chars) + systemTokens;
        var output = threads * 250 + emails * 60;   // summary + per-email assessments
        var cost = input / 1_000_000m * s.InputPricePerMTok + output / 1_000_000m * s.OutputPricePerMTok;
        return new CostEstimate(threads, emails, input, output, decimal.Round(cost, 2));
    }
}

public sealed record CostEstimate(long Threads, long Emails, long InputTokens, long OutputTokens, decimal UsdCost);
