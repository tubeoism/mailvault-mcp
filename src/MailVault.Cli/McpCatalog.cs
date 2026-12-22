using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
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

    /// <summary>
    /// Preset for people who only ask the archive questions: the look-up tools the mailvault-research skill uses, from every
    /// toolset. A server started with it alone counts as read-only.
    /// </summary>
    public const string Research = "research";

    internal static readonly IReadOnlySet<string> ResearchTools = new HashSet<string>
    {
        "get_setup_status", "get_guide", "search", "search_threads", "search_emails", "get_thread", "get_email", "get_attachment_text",
        "find_precedents", "get_insight", "get_timeline", "list_topics", "list_profiles", "get_profile", "list_service_lines",
        "semantic_status", "get_job",
    };

    /// <summary>Parses <c>--toolsets setup,curate</c>; empty = all. Unknown names are an error so a typo never hides tools silently.</summary>
    public static IReadOnlySet<string> ParseToolsets(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value == "true") return AllToolsets.ToHashSet();
        var set = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(v => v.ToLowerInvariant()).ToHashSet();
        var unknown = set.Except(AllToolsets).Except([Research]).ToList();
        if (unknown.Count > 0) throw new ArgumentException($"Unknown toolset(s): {string.Join(", ", unknown)}. Known: {string.Join(", ", AllToolsets)}, {Research}.");
        return set;
    }

    public static IReadOnlyList<McpServerTool> Tools(McpContext ctx, IReadOnlySet<string> toolsets, bool readOnly)
    {
        var tools = new List<McpServerTool>();
        foreach (var (toolset, target) in new (string, object)[]
                 { (Setup, new SetupTools(ctx)), (Knowledge, new KnowledgeTools(ctx)), (Evidence, new EvidenceTools(ctx)), (Curate, new MailVaultTools(ctx)) })
            if (toolsets.Contains(toolset)) tools.AddRange(FromType(target));
            else if (toolsets.Contains(Research)) tools.AddRange(FromType(target).Where(t => ResearchTools.Contains(t.ProtocolTool.Name)));
        return readOnly ? tools.Where(t => t.ProtocolTool.Annotations?.ReadOnlyHint == true).ToList() : tools;
    }

    private static IEnumerable<McpServerTool> FromType(object target) =>
        target.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .Where(m => m.GetCustomAttribute<McpServerToolAttribute>() is not null)
            .Select(m => Slim(Annotate(McpServerTool.Create(m, target))));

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
        return tool;
    }

    /// <summary>
    /// The tool list is part of the AI's context in every session, so it says nothing twice: an optional argument (not in
    /// "required") needs neither <c>"default": null</c> nor "null" among its types. The title stays in the annotations only.
    /// What is nested inside an argument stays as generated.
    /// </summary>
    private static McpServerTool Slim(McpServerTool tool)
    {
        var schema = JsonNode.Parse(tool.ProtocolTool.InputSchema.GetRawText())!.AsObject();
        if (schema["properties"] is not JsonObject args) return tool;
        foreach (var arg in args.Select(p => p.Value).OfType<JsonObject>())
        {
            if (!arg.TryGetPropertyValue("default", out var value) || value is not null) continue;
            arg.Remove("default");
            if (arg["type"] is JsonArray { Count: 2 } types && types.Select(t => t!.GetValue<string>()).ToList() is var names && names.Remove("null"))
                arg["type"] = names[0];
        }
        tool.ProtocolTool.InputSchema = JsonSerializer.SerializeToElement(schema);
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
