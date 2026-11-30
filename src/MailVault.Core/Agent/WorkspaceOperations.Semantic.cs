using MailVault.Core.Semantic;

namespace MailVault.Core.Agent;

/// <summary>Search by meaning: status and the background job that computes the thread vectors.</summary>
public sealed partial class WorkspaceOperations
{
    public ToolResult SemanticStatus()
    {
        var p = SemanticService.ForWorkspace(repo).Progress();
        IReadOnlyList<string> next = !p.ModelReady
            ? ["Search by meaning uses the multilingual-e5-small model shipped with the app (models folder next to mailvault-mcp.exe); it is missing or cannot be loaded. Reinstall the app, or point update_settings semantic.model_dir at a model folder (ONNX + tokenizer.json). Keyword search works without it."]
            : p.Pending > 0 ? [$"Run start_embed to compute {p.Pending:N0} missing vector(s)."] : ["Every eligible thread has a vector; search scope=threads ranks by keywords and meaning."];
        if (p.Skipped > 0)
            next = [.. next, $"{p.Skipped:N0} of {p.TotalThreads:N0} threads get no vector by default: every email in them is DELETE (cold tier) or purged. They are still found by keywords with include_cold=true; start_embed includeDeleted=true also gives the DELETE ones a vector ({p.ColdPending:N0} without one)."];
        return new ToolResult(p, p.Problem is null ? null : [p.Problem], next);
    }

    /// <summary>
    /// Background job: vectors for the threads without one or whose text changed (all, or the first <paramref name="max"/>);
    /// <paramref name="includeDeleted"/> also covers threads that are entirely DELETE.
    /// </summary>
    public JobInfo StartEmbed(JobManager jobs, int? max, bool includeDeleted = false)
    {
        var (provider, problem) = SemanticService.Configured(repo);
        if (provider is null) throw new InvalidOperationException(problem);
        return jobs.Start("embed", (progress, ct) => new SemanticService(repo, provider).Run(max is > 0 ? max : null, progress, ct, includeDeleted));
    }
}
