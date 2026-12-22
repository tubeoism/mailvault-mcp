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

    public int Threshold => Setup.WorkspaceSettings.GetInt(repo, Setup.WorkspaceSettings.Threshold);

    /// <summary>
    /// Builds the prompt for a thread. A thread that was analysed before only sends its unassessed emails (incremental
    /// update); <see cref="ThreadPrompt.EmailIds"/> is empty when there is nothing left to assess.
    /// </summary>
    public ThreadPrompt? BuildPrompt(long threadId, int maxChars = AnalysisPrompt.DefaultMaxChars)
    {
        RetentionRules.PreDecide(repo, threadId);
        using var c = repo.Db.Open();
        var thread = repo.GetThread(threadId, c);
        if (thread is null) return null;
        var emails = repo.GetThreadEmailsForPrompt(threadId, c);
        if (emails.Count == 0) return new ThreadPrompt(thread, emails, new PromptBuild("", [], false, false));
        var (part, byRule) = Targets(thread, emails.Select(e => e.Id).ToList(), c);
        if (part.Count == 0) return new ThreadPrompt(thread, emails, new PromptBuild("", [], thread.ProblemContext is not null, false));
        var targets = part.Count < emails.Count ? part : null;
        return new ThreadPrompt(thread, emails, AnalysisPrompt.Build(thread, emails, targets, maxChars, byRule));
    }

    /// <summary>Most emails one claim asks the AI to assess; a longer thread is scored in parts, one claim each.</summary>
    public const int MaxEmailsPerPart = 150;

    /// <summary>
    /// The emails the AI must assess now (in thread order, at most <see cref="MaxEmailsPerPart"/>) and how many emails a
    /// retention rule decided without it. A thread without a summary (new, or queued again by reanalyze_threads) sends every
    /// email not decided by a rule; a summarised thread sends only its unassessed emails (incremental update or next part).
    /// </summary>
    private (IReadOnlyList<long> Part, int ByRule) Targets(ThreadRecord thread, IReadOnlyList<long> ids, System.Data.IDbConnection c)
    {
        var byRule = repo.GetRuleDecidedEmailIds(thread.Id, c);
        var skip = thread.ProblemContext is null ? byRule : repo.GetAssessedEmailIds(thread.Id, c);
        var part = ids.Where(id => !skip.Contains(id)).Take(MaxEmailsPerPart).ToList();
        return (part, ids.Count(byRule.Contains));
    }

    /// <summary>
    /// The emails a submission must assess (the same set <see cref="BuildPrompt"/> sends) and whether that is an incremental
    /// update, read from ids only — no bodies, no prompt — with every live email of the thread. Null when the thread does not exist.
    /// </summary>
    public (IReadOnlyList<long> EmailIds, bool Incremental, IReadOnlyList<long> ThreadEmailIds)? Expected(long threadId)
    {
        using var c = repo.Db.Open();
        var thread = repo.GetThread(threadId, c);
        if (thread is null) return null;
        var ids = repo.GetThreadEmailIds(threadId, c);
        if (ids.Count == 0) return (ids, false, ids);
        var (part, _) = Targets(thread, ids, c);
        return (part, thread.ProblemContext is not null && part.Count > 0 && part.Count < ids.Count, ids);
    }

    /// <summary>
    /// Validates and stores an analysis; returns the ids the model skipped. Nothing is stored for them: the thread goes back
    /// to the queue as NeedsUpdate and the next claim asks only for those emails.
    /// </summary>
    /// <param name="truncated">Whether the prompt the agent read was cut; null rebuilds the default prompt to find out.</param>
    public IReadOnlyList<long> Submit(long threadId, ThreadAnalysis analysis, string modelLabel, long? inTok = null, long? outTok = null,
        bool? truncated = null)
    {
        var (emailIds, incremental, threadEmailIds) = Expected(threadId) ?? throw new AnalysisValidationException($"Thread {threadId} not found.");
        if (emailIds.Count == 0) { repo.MarkAnalysisDone(threadId); return []; }
        var v = AnalysisValidator.Validate(analysis, emailIds, Threshold, allowMissing: true, threadEmailIds);
        var cut = truncated ?? BuildPrompt(threadId)?.Prompt.Truncated ?? false;
        repo.SaveAnalysis(threadId, v.ProblemContext, v.ProfessionalExchangeJson, v.Assessments,
            new Repository.AnalysisMeta(modelLabel, AnalysisPrompt.EffectiveVersion(AnalysisRubric.Load(repo)), cut, incremental, inTok, outTok));
        RetentionRules.Apply(repo, threadId);
        return v.MissingEmailIds;
    }

    /// <summary>Volume left for the agent: threads, emails and approximate input tokens (≈ 3.5 characters per token).</summary>
    public CostEstimate Estimate(ThreadGroup? group = null) => Estimate(new ClaimFilter(group));

    /// <inheritdoc cref="Estimate(ThreadGroup?)"/>
    public CostEstimate Estimate(ClaimFilter filter) => Estimate(repo.GetPendingVolume(filter));

    /// <summary><see cref="Estimate(ThreadGroup?)"/> of every group, read in one pass.</summary>
    public IReadOnlyDictionary<ThreadGroup, CostEstimate> EstimateByGroup() =>
        repo.GetPendingVolumeByGroup(new ClaimFilter()).ToDictionary(g => g.Key, g => Estimate(g.Value));

    private static CostEstimate Estimate((long Threads, long Emails, long Chars) volume)
    {
        var (threads, emails, chars) = volume;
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
