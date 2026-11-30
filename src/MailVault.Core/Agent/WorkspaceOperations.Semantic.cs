using MailVault.Core.Semantic;

namespace MailVault.Core.Agent;

/// <summary>Search by meaning: status and the background job that computes the thread vectors.</summary>
public sealed partial class WorkspaceOperations
{
    public ToolResult SemanticStatus()
    {
        var p = SemanticService.ForWorkspace(repo).Progress();
        IReadOnlyList<string> next = !p.ModelReady
            ? ["Search by meaning needs a local embedding model: download multilingual-e5-small (ONNX + tokenizer.json) into a folder, then update_settings semantic.model_dir. Keyword search works without it."]
            : p.Pending > 0 ? [$"Run start_embed to compute {p.Pending:N0} missing vector(s)."] : ["Every eligible thread has a vector; search scope=threads ranks by keywords and meaning."];
        if (p.Skipped > 0)
            next = [.. next, $"{p.Skipped:N0} of {p.TotalThreads:N0} threads get no vector on purpose: every email in them is DELETE (cold tier) or purged. They are still found by keywords with include_cold=true."];
        return new ToolResult(p, p.Problem is null ? null : [p.Problem], next);
    }

    /// <summary>Background job: vectors for the threads without one or whose text changed (all, or the first <paramref name="max"/>).</summary>
    public JobInfo StartEmbed(JobManager jobs, int? max)
    {
        var (provider, problem) = SemanticService.Configured(repo);
        if (provider is null) throw new InvalidOperationException(problem);
        return jobs.Start("embed", (progress, ct) => new SemanticService(repo, provider).Run(max is > 0 ? max : null, progress, ct));
    }
}
