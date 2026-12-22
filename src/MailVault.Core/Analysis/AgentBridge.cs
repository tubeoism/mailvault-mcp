using System.Text.Json;
using System.Text.Json.Serialization;
using MailVault.Core.Data;
using MailVault.Core.Domain;

namespace MailVault.Core.Analysis;

/// <summary>
/// Claim/submit protocol that lets an external agent (Claude Desktop, Claude Code, Antigravity) perform Stage 3,
/// either through the MCP server or through plain CLI commands. Every submission is labelled with the agent's
/// channel (<see cref="Agent.AgentChannel"/>).
/// </summary>
public sealed class AgentBridge(Repository repo, Func<string>? channel = null)
{
    private readonly AnalysisService _analysis = new(repo);

    /// <summary>The AI tool doing the work (e.g. claude-code); stored as the model label of each analysis.</summary>
    public string Channel => channel?.Invoke() ?? "cli";

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <param name="EmailIds">The emails to assess (only the new ones when the thread is an incremental update).</param>
    /// <param name="Truncated">The prompt was cut to fit the claim's character budget (each email keeps an equal share).</param>
    public sealed record ClaimedThread(long ThreadId, string Group, string Entity, int EmailCount, IReadOnlyList<long> EmailIds, string Prompt,
        bool Truncated = false);
    /// <param name="RemainingPending">Threads a further claim with the same filter can get now.</param>
    /// <param name="Deferred">Threads handed back with release_threads, offered again later (or once nothing else is left).</param>
    /// <param name="LeasedByOthers">Threads other agents are working on.</param>
    public sealed record ClaimResult(string Instructions, IReadOnlyList<ClaimedThread> Threads, int RemainingPending, int Deferred = 0,
        int LeasedByOthers = 0);

    /// <summary>Default size of one claim (instructions + prompts), small enough for an agent's tool-result limit (~25k tokens).</summary>
    public const int DefaultClaimChars = 50_000;
    public const int MinClaimChars = 10_000;
    /// <summary>Largest claim (the CLI, which writes to a file, asks for this: every thread whole, up to its own prompt limit).</summary>
    public const int MaxClaimChars = 20 * AnalysisPrompt.DefaultMaxChars;
    /// <summary>Smallest prompt the first thread of a claim gets, however little budget is left after the instructions.</summary>
    private const int MinFirstPrompt = 8_000;

    // Whether the prompt handed out for a thread was cut, so submit can record it without rebuilding the prompt. Keyed by
    // workspace database and thread (bridges are short-lived; thread ids repeat across workspaces). Bounded: entries of
    // threads never submitted are dropped once it grows past MaxHandedOut.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Db, long Thread), bool> HandedOut = new();
    private const int MaxHandedOut = 10_000;
    private (string, long) Key(long threadId) => (repo.Db.Path, threadId);

    public string Instructions => AnalysisPrompt.BuildSystemPrompt(_analysis.Threshold, AnalysisRubric.Load(repo)) + """

        Workflow: for EACH thread below, read its Prompt, then call submit_analysis (MCP) or
        `mailvault-mcp submit --thread <ThreadId>` (CLI, JSON on stdin) with a JSON object:
        {"ProblemContext": "...", "ProfessionalExchange": ["..."], "EmailAssessments":
          [{"EmailId": 123, "RetentionScore": 1-5, "Disposition": "KEEP|DELETE", "Rationale": "..."}]}
        Include every EmailId listed in the thread's EmailIds (for an INCREMENTAL UPDATE these are only the new emails;
        the earlier ones are already scored). If you cannot finish a thread, call release_threads for it.
        """ + Environment.NewLine + Text.UntrustedText.Notice + Environment.NewLine + (CombineInsights ? Knowledge.InsightService.CombinedInstructions(new Knowledge.ServiceLineService(repo).Names(),
            Setup.WorkspaceSettings.Get(repo, Setup.WorkspaceSettings.Language)) : "");

    /// <summary>Scoring also asks for the thread insight (setting ai.combine_insights): one read of a kept thread instead of two.</summary>
    public bool CombineInsights => Setup.WorkspaceSettings.GetBool(repo, Setup.WorkspaceSettings.CombineInsights);

    /// <summary>
    /// Leases up to <paramref name="count"/> threads whose prompts fit in <paramref name="maxChars"/> together (with the
    /// instructions when <paramref name="withInstructions"/>). The first thread is always returned, cut to fit if needed;
    /// a later thread that does not fit whole goes back to the queue at once.
    /// </summary>
    public ClaimResult Claim(int count, string? group, string owner, int? maxChars = null, bool withInstructions = true) =>
        ClaimIn(count, new ClaimFilter(ParseGroup(group)), owner, maxChars, withInstructions);

    /// <inheritdoc cref="Claim(int, string?, string, int?, bool)"/>
    public ClaimResult ClaimIn(int count, ClaimFilter filter, string owner, int? maxChars = null, bool withInstructions = true)
    {
        count = Math.Clamp(count, 1, 20);
        var budget = Math.Clamp(maxChars ?? DefaultClaimChars, MinClaimChars, MaxClaimChars);
        var instructions = withInstructions ? Instructions : "";
        var left = budget - instructions.Length;
        var ids = repo.ClaimThreads(count, owner, AnalysisService.DefaultLease, filter);
        var threads = new List<ClaimedThread>();
        var unused = new List<long>();
        var handled = 0;
        try
        {
            foreach (var id in ids)
            {
                handled++;
                if (threads.Count > 0 && left < MinFirstPrompt) { unused.Add(id); continue; }
                var first = threads.Count == 0;
                if (_analysis.BuildPrompt(id, Math.Min(Math.Max(MinFirstPrompt, left), AnalysisPrompt.DefaultMaxChars)) is not { } built) continue;
                if (built.EmailIds.Count == 0) { repo.MarkAnalysisDone(id); continue; }   // nothing new to assess
                if (!first && (built.Prompt.Truncated || built.UserPrompt.Length > left)) { unused.Add(id); continue; }
                var t = built.Thread;
                threads.Add(new ClaimedThread(id, t.Group.ToString().ToUpperInvariant(), t.EntityName, built.Emails.Count,
                    built.EmailIds, built.UserPrompt, built.Prompt.Truncated));
                if (HandedOut.Count > MaxHandedOut) HandedOut.Clear();
                HandedOut[Key(id)] = built.Prompt.Truncated;
                left -= built.UserPrompt.Length;
            }
        }
        catch
        {
            // the agent never sees these threads: hand every lease of this claim back instead of locking them for 30 minutes
            repo.ReleaseThreads(ids);
            foreach (var id in ids) HandedOut.TryRemove(Key(id), out _);
            throw;
        }
        if (unused.Count > 0) repo.ReleaseThreads(unused);
        var (claimable, deferred, leased) = repo.CountClaimQueue(filter);
        return new ClaimResult(instructions, threads, claimable, deferred, Math.Max(0, leased - threads.Count));
    }

    /// <summary>
    /// A claim as plain text with real line breaks: an agent reads it as-is, and when its client stores a large result in a
    /// file the file can still be read in parts (a JSON string would be one huge line).
    /// </summary>
    public static string FormatText(ClaimResult r)
    {
        var sb = new System.Text.StringBuilder();
        if (r.Instructions.Length > 0) sb.AppendLine("##### INSTRUCTIONS").AppendLine(r.Instructions.TrimEnd()).AppendLine();
        sb.Append("Claimed: ").Append(r.Threads.Count).Append(" thread(s) [").Append(string.Join(", ", r.Threads.Select(t => t.ThreadId)))
          .Append("] · RemainingPending: ").Append(r.RemainingPending)
          .Append(" · Deferred: ").Append(r.Deferred).Append(" · LeasedByOthers: ").Append(r.LeasedByOthers).AppendLine();
        if (r.Threads.Count == 0) sb.AppendLine("Nothing to claim: the queue is empty for this filter (or every thread is leased).");
        foreach (var t in r.Threads)
        {
            sb.AppendLine();
            sb.Append("##### THREAD ").Append(t.ThreadId).Append(" · ").Append(t.Group).Append(" / ").Append(Text.UntrustedText.Line(t.Entity))
              .Append(" · ").Append(t.EmailCount).Append(" email(s)").AppendLine(t.Truncated ? " · TRUNCATED to fit" : "");
            sb.Append("EmailIds to assess (exactly one entry each): ").AppendLine(string.Join(", ", t.EmailIds));
            sb.AppendLine(t.Prompt.TrimEnd());
            sb.Append("##### END THREAD ").Append(t.ThreadId).AppendLine();
        }
        return sb.ToString();
    }

    public string Submit(long threadId, string analysisJson, string? owner = null)
    {
        ThreadAnalysis? a;
        try { a = JsonSerializer.Deserialize<ThreadAnalysis>(analysisJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }); }
        catch (JsonException ex) { return $"ERROR: invalid JSON — {ex.Message}"; }
        if (a is null) return "ERROR: empty analysis.";
        return Submit(threadId, a, owner);
    }

    /// <param name="owner">The submitting session (lease owner of its claims). A thread whose lease is currently held by
    /// another session is refused: this session's lease ran out and the thread was claimed again, so its result would
    /// overwrite newer work.</param>
    public string Submit(long threadId, ThreadAnalysis analysis, string? owner = null)
    {
        try
        {
            if (owner is not null && repo.GetActiveLeaseOwner(threadId) is { } holder && holder != owner)
                return $"ERROR: thread {threadId} is now leased by another session ({holder}): your lease expired and it was claimed again. Nothing saved; do not resubmit it.";
            bool? cut = HandedOut.TryRemove(Key(threadId), out var c) ? c : null;
            var missing = _analysis.Submit(threadId, analysis, Channel, truncated: cut);
            if (missing.Count > 0)
                return $"PARTIAL: thread {threadId} saved what was assessed; EmailId(s) " +
                       $"{string.Join(", ", missing)} were not assessed, so the thread is back in the queue and the next claim asks only for them."
                       + (analysis.Insight is null ? "" : " The insight was not saved (the thread is not fully scored yet).");
            return $"OK: thread {threadId} saved ({analysis.EmailAssessments.Count} assessments)." + SaveInsight(threadId, analysis.Insight, cut == true);
        }
        catch (AnalysisValidationException ex) { return "ERROR: " + ex.Message; }
    }

    /// <summary>
    /// Stores the insight sent with a score (combined pass). A bad insight never undoes the score: the thread simply stays in
    /// the insight queue. Ignored for a thread with nothing kept, and for a cut prompt (the insight pass reads it whole).
    /// </summary>
    private string SaveInsight(long threadId, Knowledge.ThreadInsight? insight, bool truncated)
    {
        if (insight is null) return "";
        if (truncated) return " Insight ignored: the prompt was truncated, the insight pass (claim_insights) will read the whole thread.";
        if (!repo.ThreadHasKeep(threadId)) return " Insight ignored: nothing in this thread is kept.";
        try
        {
            var warnings = new Knowledge.InsightService(repo).Submit(threadId, insight, Channel);
            return " Insight saved." + (warnings.Count == 0 ? "" : " " + string.Join(" ", warnings));
        }
        catch (Knowledge.InsightValidationException ex)
        {
            return $" Insight NOT saved ({ex.Message}); the scores are saved and the thread stays in the insight queue.";
        }
    }

    /// <summary>
    /// Hands threads back to the queue. They wait (2 h, doubling with each release) before a claim offers them ahead of other
    /// threads, so the same thread does not come straight back; <paramref name="reason"/> (too_long, error, out_of_scope) is
    /// only reported.
    /// </summary>
    public string Release(IEnumerable<long> threadIds, string? reason = null)
    {
        var n = repo.DeferThreads(threadIds);
        return $"Released {n} thread(s){(string.IsNullOrWhiteSpace(reason) ? "" : $" ({reason.Trim()})")}; they are offered again after the other threads.";
    }

    public object Progress()
    {
        var s = repo.GetStats();
        return new
        {
            s.Emails, s.Threads, s.ThreadsAnalyzed, s.ThreadsPending, s.ThreadsNeedingUpdate,
            Groups = new { s.Client, s.Project, s.Internal },
            Dispositions = new { s.Keep, s.Delete },
            DecidedByRuleWithoutAi = repo.CountRuleDecided(),
        };
    }

    /// <summary>The scoring queue and estimated AI input of one scope (group / client / project).</summary>
    public object Scope(ClaimFilter filter)
    {
        var (claimable, deferred, leased) = repo.CountClaimQueue(filter);
        var est = _analysis.Estimate(filter);
        return new
        {
            Filter = new { Group = filter.Group?.ToString().ToUpperInvariant(), filter.Client, filter.Project },
            Claimable = claimable, Deferred = deferred, Leased = leased,
            PendingThreads = est.Threads, PendingEmails = est.Emails, EstimatedInputTokens = est.InputTokens, EstimatedOutputTokens = est.OutputTokens,
        };
    }

    public static ThreadGroup? ParseGroup(string? g) => g?.Trim().ToUpperInvariant() switch
    {
        "CLIENT" => ThreadGroup.Client,
        "PROJECT" => ThreadGroup.Project,
        "INTERNAL" => ThreadGroup.Internal,
        null or "" => null,
        _ => throw new ArgumentException($"group '{g}' must be CLIENT, PROJECT or INTERNAL (or empty for all)."),
    };
}
