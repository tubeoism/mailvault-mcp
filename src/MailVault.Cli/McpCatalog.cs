using System.ComponentModel;
using System.Reflection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using MailVault.Core.Agent;

/// <summary>
/// Assembles what one MCP server process offers: the tools of the selected toolsets (optionally only the read-only ones),
/// one prompt per guided skill (plus analyze_batch) and the resources (setup status, skill guides, threads).
/// </summary>
internal static class McpCatalog
{
    public const string Setup = "setup", Curate = "curate", Knowledge = "knowledge", Evidence = "evidence";
    public static IReadOnlyList<string> AllToolsets { get; } = [Setup, Knowledge, Evidence, Curate];

    /// <summary>Parses <c>--toolsets setup,curate</c>; empty = all. Unknown names are an error so a typo never hides tools silently.</summary>
    public static IReadOnlySet<string> ParseToolsets(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value == "true") return AllToolsets.ToHashSet();
        var set = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(v => v.ToLowerInvariant()).ToHashSet();
        var unknown = set.Except(AllToolsets).ToList();
        if (unknown.Count > 0) throw new ArgumentException($"Unknown toolset(s): {string.Join(", ", unknown)}. Known: {string.Join(", ", AllToolsets)}.");
        return set;
    }

    public static IReadOnlyList<McpServerTool> Tools(McpContext ctx, IReadOnlySet<string> toolsets, bool readOnly)
    {
        var tools = new List<McpServerTool>();
        if (toolsets.Contains(Setup)) tools.AddRange(FromType(new SetupTools(ctx)));
        if (toolsets.Contains(Knowledge)) tools.AddRange(FromType(new KnowledgeTools(ctx)));
        if (toolsets.Contains(Evidence)) tools.AddRange(FromType(new EvidenceTools(ctx)));
        if (toolsets.Contains(Curate)) tools.AddRange(FromType(new MailVaultTools(ctx)));
        return readOnly ? tools.Where(t => t.ProtocolTool.Annotations?.ReadOnlyHint == true).ToList() : tools;
    }

    private static IEnumerable<McpServerTool> FromType(object target) =>
        target.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .Where(m => m.GetCustomAttribute<McpServerToolAttribute>() is not null)
            .Select(m => Annotate(McpServerTool.Create(m, target)));

    /// <summary>
    /// Every tool publishes explicit hints. The MCP spec reads a missing destructiveHint/openWorldHint as true, so an
    /// unannotated claim_threads looked "destructive, open world" and AI tools in auto mode refused it. Only tools marked
    /// <c>Destructive = true</c> (they delete or release something) are destructive; nothing here reaches outside the computer.
    /// </summary>
    internal static McpServerTool Annotate(McpServerTool tool)
    {
        var a = tool.ProtocolTool.Annotations ??= new ToolAnnotations();
        a.ReadOnlyHint ??= false;
        a.DestructiveHint = a.ReadOnlyHint == true ? false : a.DestructiveHint ?? false;
        a.IdempotentHint ??= a.ReadOnlyHint == true;
        a.OpenWorldHint = false;
        a.Title ??= Title(tool.ProtocolTool.Name);
        tool.ProtocolTool.Title ??= a.Title;
        return tool;
    }

    /// <summary>"claim_threads" → "Claim threads".</summary>
    internal static string Title(string name) => name.Length == 0 ? name : char.ToUpperInvariant(name[0]) + name[1..].Replace('_', ' ');

    public static IReadOnlyList<McpServerPrompt> Prompts(McpContext ctx, bool readOnly)
    {
        var prompts = SkillCatalog.All.Select(skill => McpServerPrompt.Create(
            ([Description("What the user wants to achieve, in their words (optional).")] string? request = null) =>
                SkillPrompt(skill, request, readOnly),
            new McpServerPromptCreateOptions { Name = skill.Name, Description = skill.Description })).ToList();
        if (!readOnly)
        {
            var analyze = typeof(MailVaultPrompts).GetMethod(nameof(MailVaultPrompts.AnalyzeBatch))!;
            prompts.Add(McpServerPrompt.Create(analyze, new MailVaultPrompts(ctx)));
        }
        return prompts;
    }

    internal static string SkillPrompt(SkillDoc skill, string? request, bool readOnly) =>
        $"Follow the Mail Vault guide '{skill.Name}' below to help the user" +
        (string.IsNullOrWhiteSpace(request) ? "." : $" with: {request.Trim()}") +
        (readOnly ? " NOTE: this server is read-only, so skip every step that changes data and tell the user which steps need the full configuration." : "") +
        "\n\n" + skill.FullText();

    public static IReadOnlyList<McpServerResource> Resources(McpContext ctx)
    {
        var list = new List<McpServerResource>
        {
            McpServerResource.Create(() => McpContext.Run(() => ctx.Ops.SetupStatus(), tool: "resource.setup"), new McpServerResourceCreateOptions
            {
                UriTemplate = "mailvault://setup", Name = "setup-status", Title = "Mail Vault setup status",
                Description = "Setup checklist of the workspace and the recommended next step (JSON).", MimeType = "application/json",
            }),
            McpServerResource.Create((long emailId) => McpContext.Run(() => ctx.Ops.GetEmail(emailId), tool: "resource.email"), new McpServerResourceCreateOptions
            {
                UriTemplate = "mailvault://email/{emailId}", Name = "email", Title = "Mail Vault email",
                Description = "One email in full with its source (.pst, folder) and classification (JSON).", MimeType = "application/json",
            }),
            McpServerResource.Create((long threadId) => McpContext.Run(() => ctx.Ops.GetThread(threadId, 0, 100, 3000), tool: "resource.thread"), new McpServerResourceCreateOptions
            {
                UriTemplate = "mailvault://thread/{threadId}", Name = "thread", Title = "Mail Vault thread",
                Description = "One conversation thread: classification, AI summary and its emails (JSON).", MimeType = "application/json",
            }),
        };
        list.AddRange(SkillCatalog.All.Select(skill => McpServerResource.Create(() => skill.FullText(), new McpServerResourceCreateOptions
        {
            UriTemplate = $"mailvault://guide/{skill.Name}", Name = skill.Name, Title = $"Guide: {skill.Name}",
            Description = skill.Description, MimeType = "text/markdown",
        })));
        return list;
    }
}
