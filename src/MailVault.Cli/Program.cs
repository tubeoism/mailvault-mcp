using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using MailVault.Core;
using MailVault.Core.Analysis;
using MailVault.Core.Data;
using MailVault.Core.Export;
using MailVault.Core.Ingestion;
using MailVault.Ingestion;

// MailVault agent bridge.
//   mailvault --version                        → print version
//   mailvault [mcp]                       → MCP stdio server (Claude Desktop / Claude Code)
//   MailVault.Cli progress                    → JSON progress
//   mailvault claim [--count N] [--group CLIENT|PROJECT|INTERNAL]
//   mailvault submit --thread ID [--file analysis.json]   (JSON on stdin when --file is omitted)
//   MailVault.Cli release --thread ID[,ID…]
//   MailVault.Cli ingest --source <folder|file.pst>[;…]  → ingest + thread + classify (headless)
//   MailVault.Cli classify                    → rebuild threads + classification
//   MailVault.Cli export [--out <folder>]
//   MailVault.Cli export-pst [--out file.pst] [--include-pending]  → KEEP emails into a new PST
//   MailVault.Cli domains [--min N]           → external domains/addresses found, for rule tagging
//   mailvault verify [--live false] [--files false] [--out report.xlsx]
//                                             → integrity check: PST ↔ DB reconciliation, .eml store, threads, AI coverage
//                                               (exit code 0 = clean, 4 = problems found)
// Options: --workspace <dir> (or env MAILVAULT_WORKSPACE; default D:\Data\email-processing)

Console.OutputEncoding = Encoding.UTF8;
var appVersion = System.Reflection.CustomAttributeExtensions
    .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(Cli).Assembly)?.InformationalVersion ?? "0.0.0";
if (args.Length > 0 && args[0] is "--version" or "-v" or "version")
{
    Console.WriteLine($"Mail Vault CLI {appVersion}");
    return 0;
}
var opts = Cli.Parse(args);
var command = opts.Command;
var workspacePath = opts.Get("workspace") ?? Environment.GetEnvironmentVariable("MAILVAULT_WORKSPACE") ?? Workspace.DefaultRoot;
var sourceFolder = Environment.GetEnvironmentVariable("MAILVAULT_SOURCE") ?? Workspace.DefaultSourceFolder;
var workspace = new Workspace(workspacePath, [sourceFolder]);
workspace.EnsureCreated();
var db = new StateDatabase(workspace.DatabasePath);
db.Migrate();
var repo = new Repository(db);
var bridge = new AgentBridge(repo);

WorkspaceLock? jobLock = null;
if (command is "ingest" or "classify" or "export" or "export-pst")
{
    try { jobLock = WorkspaceLock.Acquire(workspace, "cli: " + command); }
    catch (WorkspaceBusyException ex)
    {
        Console.Error.WriteLine(ex.Message);
        return 3;
    }
}
using var _ = jobLock;

switch (command)
{
    case "mcp":
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Services.AddSingleton(bridge);
        builder.Services
            .AddMcpServer(o => o.ServerInstructions =
                "Mail Vault CLI: analyse Outlook email threads for retention. Call claim_threads, analyse each thread's Prompt " +
                "with the rubric in Instructions, then submit_analysis per thread. Use get_progress to see what is left.")
            .WithStdioServerTransport()
            .WithTools<MailVaultTools>()
            .WithPrompts<MailVaultPrompts>();
        await builder.Build().RunAsync();
        return 0;
    }
    case "progress":
        Console.WriteLine(JsonSerializer.Serialize(bridge.Progress(), AgentBridge.Json));
        return 0;
    case "claim":
        Console.WriteLine(JsonSerializer.Serialize(
            bridge.Claim(int.TryParse(opts.Get("count"), out var n) ? n : 3, opts.Get("group"), "cli-" + Environment.UserName),
            AgentBridge.Json));
        return 0;
    case "submit":
    {
        if (!long.TryParse(opts.Get("thread"), out var tid)) { Console.Error.WriteLine("--thread <id> is required"); return 2; }
        var json = opts.Get("file") is { } f ? await File.ReadAllTextAsync(f, Encoding.UTF8) : await Console.In.ReadToEndAsync();
        var result = bridge.Submit(tid, json);
        Console.WriteLine(result);
        return result.StartsWith("ERROR", StringComparison.Ordinal) ? 1 : 0;
    }
    case "release":
        Console.WriteLine(bridge.Release((opts.Get("thread") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(long.Parse)));
        return 0;
    case "ingest":
    case "classify":
    {
        var pipeline = new IngestionPipeline(repo, workspace, new PstMailSourceFactory());
        var progress = new Progress<PipelineProgress>(p =>
            Console.Error.Write($"\r[{p.Stage}] {p.Done:N0}/{p.Total:N0} {Truncate(p.Detail, 70),-70}"));
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        if (command == "ingest")
        {
            var sources = (opts.Get("source") ?? sourceFolder).Split(';', StringSplitOptions.RemoveEmptyEntries)
                .SelectMany(s => Directory.Exists(s) ? Directory.GetFiles(s, "*.pst").Order(StringComparer.OrdinalIgnoreCase).ToArray() : new[] { s })
                .ToList();
            if (opts.Get("exclude") is { } ex)
                sources = sources.Where(s => !Path.GetFileName(s).Contains(ex, StringComparison.OrdinalIgnoreCase)).ToList();
            await pipeline.IngestAsync(sources, progress, null, cts.Token);
            Console.Error.WriteLine();
        }
        pipeline.BuildThreads(progress);
        Console.Error.WriteLine();
        pipeline.Classify(progress, cts.Token);
        Console.Error.WriteLine();
        Console.WriteLine(JsonSerializer.Serialize(repo.GetStats(), AgentBridge.Json));
        return 0;
    }
    case "domains":
    {
        var list = MailVault.Core.Classification.DomainDiscovery.Discover(repo, repo.LoadRules(),
            int.TryParse(opts.Get("min"), out var min) ? min : 2);
        foreach (var d in list)
            Console.WriteLine($"{d.Key,-40} {d.Emails,6} email {d.Threads,5} luồng  {d.CurrentTag,-8} {d.CurrentClientName ?? d.SuggestedName ?? "",-18} | {Truncate(d.SampleSubjects, 90)}");
        return 0;
    }
    case "export-pst":
    {
        var outPath = opts.Get("out") ?? Path.Combine(workspace.OutputRoot, $"MailVault_Keep_{DateTime.Now:yyyyMMdd_HHmm}.pst");
        var r = new PstExportService(repo, workspace).Export(
            new PstExportOptions(outPath, IncludePending: opts.Get("include-pending") == "true"), null, CancellationToken.None);
        Console.WriteLine(JsonSerializer.Serialize(r, AgentBridge.Json));
        return 0;
    }
    case "export":
    {
        var svc = new ExportService(repo, workspace);
        var summary = svc.Export(new ExportOptions(opts.Get("out") ?? workspace.OutputRoot), null, CancellationToken.None);
        Console.WriteLine(JsonSerializer.Serialize(summary, AgentBridge.Json));
        return 0;
    }
    case "verify":
    {
        var svc = new MailVault.Core.Integrity.IntegrityService(repo, workspace, new PstMailSourceFactory());
        var report = svc.Run(new MailVault.Core.Integrity.IntegrityOptions(
            CheckEmlFiles: opts.Get("files") != "false", LiveSources: opts.Get("live") != "false"));
        var outPath = opts.Get("out") ?? Path.Combine(workspace.OutputRoot, $"Reconciliation_Report_{DateTime.Now:yyyyMMdd_HHmm}.xlsx");
        MailVault.Core.Integrity.IntegrityService.WriteWorkbook(report, outPath);
        foreach (var ch in report.Checks)
            Console.WriteLine($"{(ch.Count == 0 ? "OK  " : ch.Severity == MailVault.Core.Integrity.CheckSeverity.Info ? "INFO" : ch.Severity == MailVault.Core.Integrity.CheckSeverity.Warning ? "WARN" : "FAIL")} {ch.Code,-28} {ch.Count,8:N0}  {ch.Description}");
        Console.WriteLine(report.IsClean ? "Result: OK" : "Result: ATTENTION");
        Console.WriteLine($"Report: {outPath}");
        return report.IsClean ? 0 : 4;
    }
    default:
        Console.Error.WriteLine($"Unknown command '{command}'. Commands: mcp, progress, claim, submit, release, ingest, classify, domains, export, export-pst, verify");
        return 2;
}

static string Truncate(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";

internal sealed record Cli(string Command, Dictionary<string, string> Options)
{
    public string? Get(string key) => Options.TryGetValue(key, out var v) ? v : null;

    public static Cli Parse(string[] args)
    {
        var command = args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal) ? args[0].ToLowerInvariant() : "mcp";
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
            if (args[i].StartsWith("--", StringComparison.Ordinal))
                dict[args[i][2..]] = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i] : "true";
        return new Cli(command, dict);
    }
}

[McpServerToolType]
internal sealed class MailVaultTools(AgentBridge bridge)
{
    [McpServerTool(Name = "get_progress", ReadOnly = true), Description("Counts of emails/threads and analysis progress in the MailVault workspace.")]
    public string GetProgress() => JsonSerializer.Serialize(bridge.Progress(), AgentBridge.Json);

    [McpServerTool(Name = "claim_threads"),
     Description("Lease up to `count` (1-20) unanalysed email threads for 30 minutes. Returns the scoring rubric (Instructions) and, per thread, the chronological quote-stripped emails (Prompt) and the EmailIds that must each be assessed.")]
    public string ClaimThreads(
        [Description("Number of threads to claim (1-20).")] int count = 3,
        [Description("Optional group filter: CLIENT, PROJECT or INTERNAL.")] string? group = null)
        => JsonSerializer.Serialize(bridge.Claim(count, group, "mcp"), AgentBridge.Json);

    [McpServerTool(Name = "submit_analysis"),
     Description("Save the analysis of one claimed thread. Disposition is recomputed from RetentionScore and the configured threshold.")]
    public string SubmitAnalysis(
        [Description("ThreadId from claim_threads.")] long threadId,
        [Description("Analysis with ProblemContext, ProfessionalExchange (list of bullet strings) and EmailAssessments (EmailId, RetentionScore 1-5, Disposition KEEP/DELETE, Rationale).")] ThreadAnalysis analysis)
        => bridge.Submit(threadId, analysis);

    [McpServerTool(Name = "release_threads"), Description("Return claimed threads you could not analyse to the pending queue.")]
    public string ReleaseThreads([Description("Thread ids to release.")] long[] threadIds) => bridge.Release(threadIds);
}

[McpServerPromptType]
internal sealed class MailVaultPrompts(AgentBridge bridge)
{
    [McpServerPrompt(Name = "analyze_batch"), Description("Analyse a batch of MailVault threads with the retention rubric.")]
    public string AnalyzeBatch([Description("How many threads to process in this batch.")] int count = 5) =>
        $"Use the MailVault tools to analyse {count} threads. Call claim_threads with count={count}, then for each thread " +
        "apply the rubric below to its Prompt and call submit_analysis. Report a one-line summary per thread at the end.\n\n" +
        bridge.Instructions;
}
