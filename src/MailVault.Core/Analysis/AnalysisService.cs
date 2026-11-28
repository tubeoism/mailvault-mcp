using MailVault.Core.Data;
using MailVault.Core.Domain;

namespace MailVault.Core.Analysis;

/// <summary>
/// Thread-analysis workflow for the agent (Claude through MCP or the CLI claim/submit commands): build the prompt,
/// validate and persist the results. The app itself never calls an AI service.
/// </summary>
public sealed class AnalysisService(Repository repo)
{
    public static readonly TimeSpan DefaultLease = TimeSpan.FromMinutes(30);

    public int Threshold => int.TryParse(repo.GetSetting("ai.threshold"), out var t) && t is >= 1 and <= 5 ? t : 3;

    /// <summary>
    /// Builds the prompt for a thread. A thread that was analysed before only sends its unassessed emails (incremental
    /// update); <see cref="ThreadPrompt.EmailIds"/> is empty when there is nothing left to assess.
    /// </summary>
    public ThreadPrompt? BuildPrompt(long threadId, int maxChars = AnalysisPrompt.DefaultMaxChars)
    {
        using var c = repo.Db.Open();
        var thread = repo.GetThread(threadId, c);
        if (thread is null) return null;
        var emails = repo.GetThreadEmails(threadId, c);
        if (emails.Count == 0) return new ThreadPrompt(thread, emails, new PromptBuild("", [], false, false));
        IReadOnlyCollection<long>? targets = null;
        if (thread.ProblemContext is not null)
        {
            var assessed = repo.GetAssessedEmailIds(threadId, c);
            targets = emails.Where(e => !assessed.Contains(e.Id)).Select(e => e.Id).ToList();
            if (targets.Count == 0) return new ThreadPrompt(thread, emails, new PromptBuild("", [], true, false));
        }
        return new ThreadPrompt(thread, emails, AnalysisPrompt.Build(thread, emails, targets, maxChars));
    }

    /// <summary>
    /// The emails a submission must assess (the same set <see cref="BuildPrompt"/> sends) and whether that is an incremental
    /// update, read from ids only — no bodies, no prompt. Null when the thread does not exist.
    /// </summary>
    public (IReadOnlyList<long> EmailIds, bool Incremental)? Expected(long threadId)
    {
        using var c = repo.Db.Open();
        var thread = repo.GetThread(threadId, c);
        if (thread is null) return null;
        var ids = repo.GetThreadEmailIds(threadId, c);
        if (thread.ProblemContext is null || ids.Count == 0) return (ids, false);
        var assessed = repo.GetAssessedEmailIds(threadId, c);
        var targets = ids.Where(id => !assessed.Contains(id)).ToList();
        return (targets, targets.Count > 0 && targets.Count < ids.Count);
    }

    /// <summary>Validates and stores an analysis; returns ids the model skipped (stored as KEEP/3, marked default_missing).</summary>
    /// <param name="truncated">Whether the prompt the agent read was cut; null rebuilds the default prompt to find out.</param>
    public IReadOnlyList<long> Submit(long threadId, ThreadAnalysis analysis, string modelLabel, long? inTok = null, long? outTok = null,
        bool? truncated = null)
    {
        var (emailIds, incremental) = Expected(threadId) ?? throw new AnalysisValidationException($"Thread {threadId} not found.");
        if (emailIds.Count == 0) { repo.MarkAnalysisDone(threadId); return []; }
        var v = AnalysisValidator.Validate(analysis, emailIds, Threshold, allowMissing: true);
        var cut = truncated ?? BuildPrompt(threadId)?.Prompt.Truncated ?? false;
        repo.SaveAnalysis(threadId, v.ProblemContext, v.ProfessionalExchangeJson, v.Assessments,
            new Repository.AnalysisMeta(modelLabel, AnalysisPrompt.EffectiveVersion(AnalysisRubric.Load(repo)), cut, incremental, inTok, outTok));
        RetentionRules.Apply(repo, threadId);
        return v.MissingEmailIds;
    }

    /// <summary>Volume left for the agent: threads, emails and approximate input tokens (≈ 3.5 characters per token).</summary>
    public CostEstimate Estimate(ThreadGroup? group = null)
    {
        var (threads, emails, chars) = repo.GetPendingVolume(group);
        var systemTokens = AnalysisPrompt.EstimateTokens(AnalysisPrompt.SystemPrompt.Length) * threads;
        return new CostEstimate(threads, emails, AnalysisPrompt.EstimateTokens(chars) + systemTokens, threads * 250 + emails * 60);
    }
}

/// <summary>A thread, its live emails and the prompt to send (only the emails in <see cref="EmailIds"/> are assessed).</summary>
public readonly record struct ThreadPrompt(ThreadRecord Thread, IReadOnlyList<EmailRecord> Emails, PromptBuild Prompt)
{
    public string UserPrompt => Prompt.Text;
    public IReadOnlyList<long> EmailIds => Prompt.EmailIds;
}

public sealed record CostEstimate(long Threads, long Emails, long InputTokens, long OutputTokens);
