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
    public sealed record ClaimedThread(long ThreadId, string Group, string Entity, int EmailCount, IReadOnlyList<long> EmailIds, string Prompt);
    public sealed record ClaimResult(string Instructions, IReadOnlyList<ClaimedThread> Threads, int RemainingPending);

    public string Instructions => AnalysisPrompt.BuildSystemPrompt(_analysis.Threshold, AnalysisRubric.Load(repo)) + """

        Workflow: for EACH thread below, read its Prompt, then call submit_analysis (MCP) or
        `mailvault-mcp submit --thread <ThreadId>` (CLI, JSON on stdin) with a JSON object:
        {"ProblemContext": "...", "ProfessionalExchange": ["..."], "EmailAssessments":
          [{"EmailId": 123, "RetentionScore": 1-5, "Disposition": "KEEP|DELETE", "Rationale": "..."}]}
        Include every EmailId listed in the thread's EmailIds (for an INCREMENTAL UPDATE these are only the new emails;
        the earlier ones are already scored). If you cannot finish a thread, call release_threads for it.
        """;

    public ClaimResult Claim(int count, string? group, string owner)
    {
        count = Math.Clamp(count, 1, 20);
        var g = ParseGroup(group);
        var ids = repo.ClaimThreads(count, owner, AnalysisService.DefaultLease, g, maxEmails: 150);
        var threads = new List<ClaimedThread>();
        foreach (var id in ids)
        {
            if (_analysis.BuildPrompt(id) is not { } built) continue;
            if (built.EmailIds.Count == 0) { repo.MarkAnalysisDone(id); continue; }   // nothing new to assess
            var t = built.Thread;
            threads.Add(new ClaimedThread(id, t.Group.ToString().ToUpperInvariant(), t.EntityName, built.Emails.Count,
                built.EmailIds, built.UserPrompt));
        }
        var remaining = (int)repo.GetPendingVolume(g).Threads - threads.Count;
        return new ClaimResult(Instructions, threads, Math.Max(0, remaining));
    }

    public string Submit(long threadId, string analysisJson)
    {
        ThreadAnalysis? a;
        try { a = JsonSerializer.Deserialize<ThreadAnalysis>(analysisJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }); }
        catch (JsonException ex) { return $"ERROR: invalid JSON — {ex.Message}"; }
        if (a is null) return "ERROR: empty analysis.";
        return Submit(threadId, a);
    }

    public string Submit(long threadId, ThreadAnalysis analysis)
    {
        try
        {
            var missing = _analysis.Submit(threadId, analysis, Channel);
            return missing.Count == 0
                ? $"OK: thread {threadId} saved ({analysis.EmailAssessments.Count} assessments)."
                : $"OK with warnings: thread {threadId} saved; EmailId(s) {string.Join(", ", missing)} were not assessed and were kept by default.";
        }
        catch (AnalysisValidationException ex) { return "ERROR: " + ex.Message; }
    }

    public string Release(IEnumerable<long> threadIds)
    {
        var list = threadIds.ToList();
        repo.ReleaseThreads(list);
        return $"Released {list.Count} thread(s).";
    }

    public object Progress()
    {
        var s = repo.GetStats();
        return new
        {
            s.Emails, s.Threads, s.ThreadsAnalyzed, s.ThreadsPending, s.ThreadsFailed,
            Groups = new { s.Client, s.Project, s.Internal },
            Dispositions = new { s.Keep, s.Delete },
        };
    }

    public static ThreadGroup? ParseGroup(string? g) => g?.Trim().ToUpperInvariant() switch
    {
        "CLIENT" => ThreadGroup.Client,
        "PROJECT" => ThreadGroup.Project,
        "INTERNAL" => ThreadGroup.Internal,
        _ => null,
    };
}
