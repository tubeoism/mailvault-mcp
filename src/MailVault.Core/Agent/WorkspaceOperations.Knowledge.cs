using MailVault.Core.Knowledge;

namespace MailVault.Core.Agent;

/// <summary>Knowledge: service lines, the insight pass, profiles, precedents and timelines.</summary>
public sealed partial class WorkspaceOperations
{
    public ServiceLineService ServiceLines => new(repo);
    public InsightService Insights => new(repo);
    public ProfileService Profiles => new(repo);
    public KnowledgeQueries Knowledge => new(repo);

    public ToolResult ListServiceLines()
    {
        var lines = ServiceLines.List();
        return new ToolResult(new { ServiceLines = lines, Suggested = lines.Count == 0 ? ServiceLineService.Suggested.Select(s => new { s.Name, s.Keywords }) : null },
            NextSteps: lines.Count == 0 ? ["No service lines yet: propose the Suggested list to the user, adapt names/keywords with them, then upsert_service_line each."] : null);
    }

    public ToolResult UpsertServiceLine(string name, string? keywords, string? folderKeywords, string? note)
    {
        var s = ServiceLines.Upsert(name, keywords, folderKeywords, note);
        var warnings = new SearchIndexWarning(repo).Warnings();
        return new ToolResult(s, warnings, [$"{s.Threads} thread(s) now belong to '{s.Name}' by keyword; the insight pass and set_thread_service_lines add more."]);
    }

    public ToolResult SetThreadServiceLines(IReadOnlyCollection<long> threadIds, IReadOnlyCollection<string> lines, string? mode) =>
        new(new { Changed = ServiceLines.SetManual(threadIds, lines, mode ?? "add") });

    /// <summary>A claim of the insight pass as text (<see cref="InsightService.FormatText"/>).</summary>
    public string ClaimInsights(int count, string? group, string? client, string owner, int? maxChars = null, string? project = null,
        bool withInstructions = true)
    {
        var claim = Insights.Claim(count, group, client, owner, maxChars, project, withInstructions);
        return InsightService.FormatText(claim,
            claim.Threads.Count > 0 ? $"Submit each thread with submit_insights; {claim.Remaining} more after this batch."
            : claim.Remaining == 0 ? "Every eligible thread has an insight."
            : $"Nothing to claim: {claim.Remaining} thread(s) still need an insight but are leased or outside this filter.");
    }

    public ToolResult FindPrecedents(string question, string? client, string? serviceLine, int limit)
    {
        IReadOnlyList<long>? byMeaning = null;
        // The model (seconds to load) is only loaded when vectors exist for it (checked without loading).
        if (Semantic.SemanticService.Status(repo) is { ModelReady: true, Embedded: > 0 }
            && Semantic.SemanticService.ForWorkspace(repo) is { Ready: true } sem)
            byMeaning = sem.Nearest(question).Select(n => n.ThreadId).ToList();
        var list = Knowledge.FindPrecedents(question, client, serviceLine, limit, byMeaning);
        var p = Insights.Progress();
        var warnings = new List<string>();
        if (byMeaning is null) warnings.Add("Matched by words only (no embedding model or no vectors yet): rephrasings may be missed.");
        if (p.Done == 0) warnings.Add("No thread has an insight yet: precedents come from the insight pass (claim_insights). Use `search` meanwhile.");
        else if (p.Pending > 0) warnings.Add($"{p.Pending} analysed thread(s) have no insight yet and are not covered.");
        return new ToolResult(list, warnings,
            list.Count == 0 ? ["No precedent found: try other words, or `search` (scope threads) over the full text."]
                            : ["Read the most relevant threads with get_thread before relying on them; cite T<id> and E<id>/T<id>."],
            list.Select(x => x.Citation).ToList());
    }

    public ToolResult ProfileBrief(string kind, string name)
    {
        var b = Profiles.Brief(kind, name);
        return new ToolResult(b, b.Warnings,
            ["Write every section from this data (keep what is still right in Previous), then call submit_profile. Show the user the overview first if they want to review."]);
    }

    public ToolResult SubmitProfile(string kind, string name, IReadOnlyDictionary<string, string> sections)
    {
        try
        {
            var p = Profiles.Submit(kind, name, sections, Channel());
            return new ToolResult(new { p.Kind, p.Name, p.Version, p.Status, Sections = p.Sections.Select(s => s.Key) },
                NextSteps: ["Offer export_profile (Markdown file) or to turn it into a Word document."]);
        }
        catch (ProfileValidationException ex) { throw new ArgumentException(ex.Message); }
    }

    public ToolResult GetProfile(string kind, string name)
    {
        var p = Profiles.Get(kind, name);
        if (p is null)
            return new ToolResult(null, null, [$"No profile yet for {kind} '{name}': use the mailvault-profile skill (claim_profile → submit_profile)."]);
        return new ToolResult(p, p.Status == ProfileStatus.Stale ? ["Newer insights exist in this scope: the profile may be out of date (update it with claim_profile)."] : null);
    }

    public string ExportProfile(string kind, string name, string? folder, string? format = null)
    {
        var target = string.IsNullOrWhiteSpace(folder) ? Path.Combine(workspace.OutputRoot, "Profiles") : AgentPath(folder, output: true);
        // the file, not the folder: several profiles can go to the same folder of the user, but none replaces a file there
        AgentOutput(Profiles.ExportPath(kind, name, target, format), "", folder: false);
        return Profiles.Export(kind, name, target, format);
    }

    /// <summary>Warns when keyword rules ran on an incomplete full-text index.</summary>
    private sealed class SearchIndexWarning(Data.Repository r)
    {
        public IReadOnlyList<string>? Warnings() => new Search.SearchService(r).IndexComplete ? null
            : ["The search index is incomplete, so keyword rules missed older emails: run start_reindex, then reclassify."];
    }
}
