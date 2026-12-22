using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using MailVault.Core;
using MailVault.Core.Sources;
using MailVault.Core.Analysis;
using MailVault.Core.Data;
using MailVault.Core.Export;
using MailVault.Core.Ingestion;
using MailVault.Ingestion;

// MailVault agent bridge.
//   mailvault-mcp --version                        → print version
//   mailvault-mcp [mcp] [--toolsets setup,curate] [--read-only]
//                                             → MCP stdio server (Claude Desktop / Claude Code / Antigravity);
//                                               --read-only offers only the tools that never write; the preset
//                                               "--toolsets research" is the small read-only set for asking questions
//   MailVault.Cli progress                    → JSON progress
//   mailvault-mcp claim [--count N] [--group CLIENT|PROJECT|INTERNAL]
//   mailvault-mcp submit --thread ID [--file analysis.json]   (JSON on stdin when --file is omitted)
//   MailVault.Cli release --thread ID[,ID…]
//   MailVault.Cli ingest --source <folder|file.pst>[;…]  → ingest + thread + classify (headless)
//   MailVault.Cli classify                    → rebuild threads + classification
//   MailVault.Cli export [--out <folder>]
//   MailVault.Cli export-pst [--out file.pst] [--include-pending]  → KEEP emails into a new PST
//   MailVault.Cli export-mbox [--out folder] [--include-pending]  → KEEP emails as mbox files
//   MailVault.Cli domains [--min N]           → external domains/addresses found, for rule tagging
//   mailvault-mcp tag --key <domain|address> --tag CLIENT|INTERNAL|NEUTRAL|PROJECT_PARTY|NONE [--name <client/party name>]
//                 [--project <name> --role client|target|advisor|counterparty|other]
//   mailvault-mcp set-group --thread ID[,ID…] --group CLIENT|PROJECT|INTERNAL [--client X] [--project Y] [--topic Z] [--note …]
//   mailvault-mcp set-group --thread ID[,ID…] --clear
//   mailvault-mcp mcp-install [--client all|claude-desktop|claude-code|antigravity] [--check] [--read-only] [--toolsets …]
//                                             → add/update the "mailvault" MCP server in the AI tools (--check: report only)
//   mailvault-mcp skills-install [--check] [--zip <folder>]
//                                             → guided skills into Claude Code (~/.claude/skills); --zip writes one .zip per
//                                               skill for upload in Claude Desktop (Settings → Capabilities → Skills)
//   mailvault-mcp skills-plugin [--out <folder>] [--exe <mailvault-mcp.exe>] [--no-mcp] [--read-only] [--toolsets …]
//                                             → one plugin "mailvault" (every skill + the mailvault-mcp server for this
//                                               workspace) in a local marketplace plus mailvault.zip for Upload plugin in the
//                                               Claude desktop app; default <workspace>\Output\Plugin. --exe: the server
//                                               command (default: this exe). The workspace database is not touched.
//   mailvault-mcp setup-status                    → setup checklist and the next step (JSON)
//   mailvault-mcp reindex                         → (re)build the full-text search index (once after upgrading)
//   mailvault-mcp extract-attachments [--max N]   → read the text of attachments not read yet (PDF, Office, text; no OCR)
//   mailvault-mcp embed [--max N] [--include-deleted] → meaning vectors for search by meaning (model shipped with the app)
//   mailvault-mcp fingerprint [--verify]          → record missing .eml SHA-256 fingerprints (--verify: re-check all)
//   mailvault-mcp repair-store [--apply]          → stored .eml files that are missing or not the recorded ones; --apply has
//                                               the next scan read them again from the source (emails under legal hold: report only)
//   mailvault-mcp perf [--repeat N] [--db file.db] [--copy-to snapshot.db]
//                                             → time the queries behind the desktop pages (database opened read-only, never
//                                               migrated); --copy-to writes a consistent snapshot to measure an upgrade on a copy
//   mailvault-mcp verify-evidence <folder>        → re-check an evidence pack (exit code 0 = intact, 4 = problems)
//   mailvault-mcp verify [--live false] [--files false] [--out report.xlsx]
//                                             → integrity check: PST ↔ DB reconciliation, .eml store, threads, AI coverage
//                                               (exit code 0 = clean, 4 = problems found)
// Options: --workspace <dir> (or env MAILVAULT_WORKSPACE; else the folder chosen in the desktop app; else Documents\mailvault-mcp)

Console.OutputEncoding = Encoding.UTF8;
var appVersion = System.Reflection.CustomAttributeExtensions
    .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(Cli).Assembly)?.InformationalVersion ?? "0.0.0";
if (args.Length > 0 && args[0] is "--version" or "-v" or "version")
{
    Console.WriteLine($"Mail Vault MCP {appVersion}");
    return 0;
}
// Help must not fall through to the default command (mcp), which opens and migrates the workspace database.
if (args.Length > 0 && args[0] is "--help" or "-h" or "/?" or "help")
{
    Console.WriteLine($"Mail Vault MCP {appVersion}");
    Console.WriteLine("Usage: mailvault-mcp <command> [--workspace <folder>] [options]   (no command = MCP server over stdio)");
    Console.WriteLine("Commands: mcp, mcp-install, skills-install, skills-plugin, setup-status, reindex, extract-attachments, embed, fingerprint, repair-store, verify-evidence, progress, claim, submit, release, ingest, classify, domains, tag, set-group, export, export-pst, export-mbox, verify, perf, restore");
    return 0;
}
var opts = Cli.Parse(args);
var command = opts.Command;
string workspacePath;
try { workspacePath = opts.Get("workspace") ?? Workspace.ResolveDefault(); }
catch (InvalidOperationException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}
// Read-only measurement: must not create, migrate or checkpoint the workspace database.
if (command == "perf") return PerfCommand.Run(opts, workspacePath);
// Optional extra source folder (read-only): scanned when the workspace has no source list yet, always protected.
var sourceFolder = Environment.GetEnvironmentVariable("MAILVAULT_SOURCE");
var workspace = new Workspace(workspacePath, sourceFolder is null ? [] : [sourceFolder]);
workspace.EnsureCreated();
MailVault.Core.Diagnostics.Perf.Configure(workspace.LogsRoot, command == "mcp" ? "mcp" : "cli:" + command);
// Before anything opens the database: puts a backup back in its place (the current one is backed up first).
if (command == "restore")
{
    var backupFile = args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal) ? args[1] : opts.Get("file");
    if (string.IsNullOrWhiteSpace(backupFile))
    {
        Console.Error.WriteLine($"Usage: mailvault-mcp restore <backup .db> [--workspace <folder>]   (backups: {Path.Combine(workspace.Root, StateDatabase.BackupFolder)})");
        return 2;
    }
    try
    {
        var r = MailVault.Core.Data.WorkspaceRestore.Restore(workspace, backupFile);
        Console.WriteLine($"Restored {r.Restored}.");
        if (r.PreviousSavedAs.Length > 0) Console.WriteLine($"The database it replaced was saved as {r.PreviousSavedAs}.");
        return 0;
    }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or WorkspaceBusyException or IOException)
    {
        Console.Error.WriteLine(ex.Message);
        return 3;
    }
}
var db = new StateDatabase(workspace.DatabasePath);
var repo = new Repository(db);
void PrepareWorkspace(IProgress<string>? progress)
{
    db.Migrate(progress);
    WorkspaceGuard.EnsureOutsideSources(workspace.Root, SourceList.ProtectedRoots(repo, sourceFolder is null ? [] : [sourceFolder]));
}
// The MCP server answers initialize at once and upgrades the database in the background (backup first, as always): on a
// large workspace that takes minutes, longer than AI tools wait for a server to start. Tools wait for it (McpContext.Run).
var upgrade = WorkspaceUpgrade.Completed;
var upgradeLog = Task.CompletedTask;
if (command == "mcp")
{
    upgrade = WorkspaceUpgrade.Start(PrepareWorkspace);
    upgradeLog = upgrade.Completion.ContinueWith(_ => Console.Error.WriteLine(upgrade.State == WorkspaceUpgrade.UpgradeState.Ready
        ? $"mailvault-mcp: workspace ready ({upgrade.Elapsed.TotalSeconds:0.0} s)."
        : $"mailvault-mcp: workspace not ready: {upgrade.Error?.Message}"), TaskScheduler.Default);
}
// Packing the skills reads no data: never upgrade a workspace database for it (an older installed app may still use it).
else if (command != "skills-plugin") PrepareWorkspace(null);
// The AI tool behind an MCP session: --client (written by the installer), else the name the tool sends when it connects.
ModelContextProtocol.Server.McpServer? mcpServer = null;
var clientArg = opts.Get("client");
string Channel() => command == "mcp"
    ? MailVault.Core.Agent.AgentChannel.Normalize(clientArg ?? mcpServer?.ClientInfo?.Name)
    : "cli";
var bridge = new AgentBridge(repo, Channel);

WorkspaceLock? jobLock = null;
if (command is "ingest" or "classify" or "export" or "export-pst" or "export-mbox" or "reindex" or "fingerprint" or "repair-store" or "extract-attachments" or "embed")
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
        Repository.SetActor(() => $"mcp:{Channel()}/{Environment.UserName}");
        IReadOnlySet<string> toolsets;
        try { toolsets = McpCatalog.ParseToolsets(opts.Get("toolsets")); }
        catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); return 2; }
        var readOnly = opts.Get("read-only") == "true" || toolsets.SetEquals([McpCatalog.Research]);
        var ctx = new McpContext(bridge, new MailVault.Core.Agent.WorkspaceOperations(repo, workspace) { Channel = Channel },
            new MailVault.Core.Agent.JobManager(workspace), new MailSourceFactory(), sourceFolder);
        McpContext.Upgrade = upgrade;
        builder.Services.AddSingleton(ctx);
        builder.Services
            .AddMcpServer(o => o.ServerInstructions = McpContext.ServerInstructions + (readOnly ? McpContext.ReadOnlyNote : ""))
            .WithStdioServerTransport()
            .WithTools(McpCatalog.Tools(ctx, toolsets, readOnly))
            .WithPrompts(McpCatalog.Prompts(ctx, readOnly))
            .WithResources(McpCatalog.Resources(ctx));
        var host = builder.Build();
        mcpServer = host.Services.GetService<ModelContextProtocol.Server.McpServer>();
        await host.RunAsync();
        // The client went away mid-upgrade: finish it (migration steps are transactions) rather than redo the backup
        // in the next session. Whatever stops the process here leaves at most a ".partial" copy, removed next time.
        if (upgrade.State == WorkspaceUpgrade.UpgradeState.Running)
        {
            Console.Error.WriteLine($"mailvault-mcp: client disconnected; finishing the workspace upgrade ({upgrade.Phase}).");
            await upgrade.Completion;
        }
        await upgradeLog;
        return 0;
    }
    case "progress":
        Console.WriteLine(JsonSerializer.Serialize(bridge.Progress(), AgentBridge.Json));
        return 0;
    case "claim":
        Console.WriteLine(JsonSerializer.Serialize(
            bridge.Claim(int.TryParse(opts.Get("count"), out var n) ? n : 3, opts.Get("group"), "cli-" + Environment.UserName,
                int.TryParse(opts.Get("max-chars"), out var mc) ? mc : AgentBridge.MaxClaimChars),
            AgentBridge.Json));
        return 0;
    case "submit":
    {
        if (!long.TryParse(opts.Get("thread"), out var tid)) { Console.Error.WriteLine("--thread <id> is required"); return 2; }
        var json = opts.Get("file") is { } f ? await File.ReadAllTextAsync(f, Encoding.UTF8) : await Console.In.ReadToEndAsync();
        var result = bridge.Submit(tid, json, "cli-" + Environment.UserName);
        Console.WriteLine(result);
        return result.StartsWith("ERROR", StringComparison.Ordinal) ? 1 : 0;
    }
    case "release":
        Console.WriteLine(bridge.Release((opts.Get("thread") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(long.Parse)));
        return 0;
    case "ingest":
    case "classify":
    {
        var pipeline = new IngestionPipeline(repo, workspace, new MailSourceFactory());
        var progress = new Progress<PipelineProgress>(p =>
            Console.Error.Write($"\r[{p.Stage}] {p.Done:N0}/{p.Total:N0} {Truncate(p.Detail, 70),-70}"));
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        if (command == "ingest")
        {
            // --source a;b (files or folders, searched with sub-folders), else the workspace's source list, else MAILVAULT_SOURCE.
            var sources = opts.Get("source") is { } given
                ? given.Split(';', StringSplitOptions.RemoveEmptyEntries).SelectMany(s => Directory.Exists(s) ? SourceList.FilesOf(s) : [s]).ToList()
                : SourceList.Load(repo).Count > 0 ? SourceList.FilesToScan(SourceList.Load(repo)).ToList()
                : sourceFolder is null ? [] : SourceList.FilesOf(sourceFolder).ToList();
            if (sources.Count == 0) { Console.Error.WriteLine("No .pst/.ost/.mbox files: pass --source <file|folder>[;…] or add sources in the desktop app."); return 2; }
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
    case "export-mbox":
    {
        var outDir = opts.Get("out") ?? Path.Combine(workspace.OutputRoot, $"MailVault_Keep_{DateTime.Now:yyyyMMdd_HHmm}_mbox");
        var r = new MboxExportService(repo, workspace).Export(
            new MboxExportOptions(outDir, IncludePending: opts.Get("include-pending") == "true"), null, CancellationToken.None);
        Console.WriteLine(JsonSerializer.Serialize(r, AgentBridge.Json));
        return 0;
    }
    case "export":
    {
        var svc = new ExportService(repo, workspace);
        var summary = svc.Export(new ExportOptions(opts.Get("out") ?? workspace.OutputRoot, Scope: ExportScopeItem.ParseList(opts.Get("scope"))), null, CancellationToken.None);
        Console.WriteLine(JsonSerializer.Serialize(summary, AgentBridge.Json));
        return 0;
    }
    case "tag":
    {
        var ops = new MailVault.Core.Agent.WorkspaceOperations(repo, workspace);
        if (opts.Get("key") is not { } key || opts.Get("tag") is not { } tag) { Console.Error.WriteLine("--key and --tag are required"); return 2; }
        try
        {
            Console.WriteLine(JsonSerializer.Serialize(ops.TagParticipants(
                [new MailVault.Core.Agent.TagItem(key, tag, opts.Get("name"), opts.Get("project"), opts.Get("role"))]), AgentBridge.Json));
            return 0;
        }
        catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); return 2; }
    }
    case "set-group":
    {
        var ops = new MailVault.Core.Agent.WorkspaceOperations(repo, workspace);
        var ids = (opts.Get("thread") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(long.Parse).ToList();
        try
        {
            object r = opts.Get("clear") == "true"
                ? ops.ClearThreadClassification(ids)
                : ops.SetThreadClassification(ids, opts.Get("group") ?? "", opts.Get("client"), opts.Get("project"), opts.Get("topic"), opts.Get("note"));
            Console.WriteLine(JsonSerializer.Serialize(r, AgentBridge.Json));
            return 0;
        }
        catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); return 2; }
    }
    case "mcp-install":
    {
        var installer = new MailVault.Core.Agent.McpClientInstaller(MailVault.Core.Agent.McpClientPaths.Current());
        try { McpCatalog.ParseToolsets(opts.Get("toolsets")); }
        catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); return 2; }
        var spec = MailVault.Core.Agent.McpServerSpec.ForWorkspace(Environment.ProcessPath!, workspace.Root,
            readOnly: opts.Get("read-only") == "true", toolsets: opts.Get("toolsets"));
        var which = (opts.Get("client") ?? "all").ToLowerInvariant();
        var kinds = Enum.GetValues<MailVault.Core.Agent.McpClientKind>().Where(k => which == "all" || which == k switch
        {
            MailVault.Core.Agent.McpClientKind.ClaudeDesktop => "claude-desktop",
            MailVault.Core.Agent.McpClientKind.ClaudeCode => "claude-code",
            _ => "antigravity",
        }).ToList();
        if (kinds.Count == 0) { Console.Error.WriteLine("--client must be all, claude-desktop, claude-code or antigravity"); return 2; }
        int failures = 0;
        foreach (var k in kinds)
        {
            var name = MailVault.Core.Agent.McpClientInstaller.DisplayName(k);
            if (opts.Get("check") == "true")
            {
                var st = installer.Inspect(k, spec);
                Console.WriteLine($"{name,-16} {st.State}");
                foreach (var f in st.Files) Console.WriteLine($"    {f.State,-11} {f.Path}{(f.Detail is null ? "" : " — " + f.Detail)}");
                continue;
            }
            if (installer.ConfigFiles(k).Count == 0) { Console.WriteLine($"{name,-16} not installed — skipped"); continue; }
            var r = installer.Install(k, spec);
            if (r.Error is not null) failures++;
            Console.WriteLine($"{name,-16} {(r.Error is not null ? "ERROR " + r.Error : r.Changed ? "updated: " + string.Join(", ", r.Written) : "already up to date")}");
            foreach (var b in r.Backups) Console.WriteLine($"    backup: {b}");
        }
        return failures == 0 ? 0 : 1;
    }
    case "skills-install":
    {
        var installer = MailVault.Core.Agent.SkillInstaller.Current();
        if (opts.Get("zip") is { } zipFolder && zipFolder != "true")
        {
            foreach (var z in installer.ExportPackages(Path.GetFullPath(zipFolder))) Console.WriteLine($"package: {z}");
            return 0;
        }
        if (opts.Get("check") == "true")
        {
            foreach (var st in installer.Inspect()) Console.WriteLine($"{st.Name,-24} {st.State,-11} {st.Folder}");
            return 0;
        }
        var r = installer.InstallClaudeCode();
        foreach (var w in r.Written) Console.WriteLine($"written: {w}");
        foreach (var b in r.Backups) Console.WriteLine($"backup:  {b}");
        if (r.Error is not null) { Console.Error.WriteLine("ERROR " + r.Error); return 1; }
        if (!r.Changed) Console.WriteLine("Claude Code skills already up to date.");
        return 0;
    }
    case "skills-plugin":
    {
        try { McpCatalog.ParseToolsets(opts.Get("toolsets")); }
        catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); return 2; }
        var server = opts.Get("no-mcp") == "true" ? null
            : MailVault.Core.Agent.McpServerSpec.ForWorkspace(
                opts.Get("exe") is { } exe && exe != "true" ? Path.GetFullPath(exe) : Environment.ProcessPath!, workspace.Root,
                readOnly: opts.Get("read-only") == "true", toolsets: opts.Get("toolsets"));
        var outFolder = opts.Get("out") is { } o && o != "true" ? Path.GetFullPath(o) : Path.Combine(workspace.OutputRoot, "Plugin");
        var r = MailVault.Core.Agent.SkillInstaller.Current().ExportPlugin(outFolder, server);
        if (r.Error is not null) { Console.Error.WriteLine("ERROR " + r.Error); return 1; }
        Console.WriteLine(r.Changed ? $"plugin: {r.PluginFolder} ({r.Written.Count} file(s) written)" : $"plugin: {r.PluginFolder} (already up to date)");
        Console.WriteLine($"zip:    {r.ZipPath}");
        Console.WriteLine("Claude desktop app / claude.ai: Customize > Plugins > Add > Upload plugin, choose the zip.");
        Console.WriteLine("Install in Claude Code:");
        foreach (var c in r.InstallCommands) Console.WriteLine("  " + c);
        return 0;
    }
    case "reindex":
    {
        Console.WriteLine("Building the search index…");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        new MailVault.Core.Search.SearchService(repo).Rebuild();
        Console.WriteLine($"Done in {sw.Elapsed.TotalSeconds:N0} s.");
        return 0;
    }
    case "embed":
    {
        var sem = MailVault.Core.Semantic.SemanticService.ForWorkspace(repo);
        if (!sem.Ready) { Console.Error.WriteLine(MailVault.Core.Semantic.SemanticService.Configured(repo).Problem); return 2; }
        int? max = int.TryParse(opts.Get("max"), out var mx) && mx > 0 ? mx : null;
        var progress = new Progress<PipelineProgress>(p => Console.Error.Write($"\r{p.Stage}: {p.Done:N0}/{p.Total:N0}   "));
        var r = sem.Run(max, progress, includeDeleted: opts.Get("include-deleted") == "true");
        Console.Error.WriteLine();
        Console.WriteLine($"Vectors {r.Embedded:N0} new/changed, {r.Unchanged:N0} unchanged, {r.Remaining:N0} remaining ({r.Seconds:N0} s).");
        return 0;
    }
    case "extract-attachments":
    {
        int? max = int.TryParse(opts.Get("max"), out var m) && m > 0 ? m : null;
        var progress = new Progress<PipelineProgress>(p => Console.Error.Write($"\r{p.Stage}: {p.Done:N0}/{p.Total:N0}   "));
        var r = new MailVault.Core.Attachments.AttachmentService(repo, workspace).Run(max, progress);
        Console.Error.WriteLine();
        Console.WriteLine($"Emails {r.Emails:N0}, attachments {r.Attachments:N0} ({r.NewTexts:N0} read, {r.ReusedTexts:N0} already known), errors {r.Errors:N0}, remaining {r.Remaining:N0}.");
        return 0;
    }
    case "fingerprint":
    {
        var r = new MailVault.Core.Evidence.FingerprintService(repo, workspace).Run(opts.Get("verify") == "true");
        Console.WriteLine($"Recorded {r.Hashed:N0}, verified {r.Verified:N0}, changed {r.Changed.Count:N0}, missing {r.Missing:N0}.");
        foreach (var id in r.Changed) Console.WriteLine($"  changed: E{id}");
        return r.Changed.Count == 0 ? 0 : 4;
    }
    case "repair-store":
    {
        var apply = opts.Get("apply") == "true";
        var progress = new Progress<PipelineProgress>(p => Console.Error.Write($"\r{p.Stage}: {p.Done:N0}/{p.Total:N0}   "));
        var r = new MailVault.Core.Evidence.StoreRepairService(repo, workspace).Run(apply, progress);
        Console.Error.WriteLine();
        Console.WriteLine($"Checked {r.Checked:N0} email(s): {r.Findings.Count:N0} with a missing or changed .eml.");
        foreach (var f in r.Findings.Take(200))
            Console.WriteLine($"  E{f.EmailId}: {f.Problem.ToString().ToLowerInvariant()}{(f.Held ? " — under legal hold, not touched" : f.Source is null ? " — source file not reachable" : "")}");
        if (r.Findings.Count > 200) Console.WriteLine($"  … {r.Findings.Count - 200:N0} more");
        if (r.Findings.Count == 0) return 0;
        Console.WriteLine(apply
            ? $"{r.Requeued:N0} email(s) will be read again: run the scan (ingest) now."
            : $"Nothing was changed. Run again with --apply to have the next scan read {r.Findings.Count(f => f.Repairable):N0} of them again from the source.");
        return 4;
    }
    case "verify-evidence":
    {
        var folder = args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal) ? args[1] : opts.Get("folder");
        if (string.IsNullOrWhiteSpace(folder)) { Console.Error.WriteLine("Usage: mailvault-mcp verify-evidence <folder>"); return 2; }
        try
        {
            var v = MailVault.Core.Evidence.EvidencePackService.Verify(folder);
            Console.WriteLine($"Manifest: {(v.ManifestIntact ? "intact" : "CHANGED")} · {v.Checked} email(s) checked");
            foreach (var p in v.Problems) Console.WriteLine($"  {p.File}: {p.Problem}");
            Console.WriteLine(v.Ok ? "Result: OK — the pack is unchanged." : "Result: PROBLEMS FOUND");
            return v.Ok ? 0 : 4;
        }
        catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); return 2; }
    }
    case "setup-status":
        Console.WriteLine(JsonSerializer.Serialize(new MailVault.Core.Agent.WorkspaceOperations(repo, workspace).SetupStatus(), McpContext.Json));
        return 0;
    case "verify":
    {
        var svc = new MailVault.Core.Integrity.IntegrityService(repo, workspace, new MailSourceFactory());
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
        Console.Error.WriteLine($"Unknown command '{command}'. Commands: mcp, mcp-install, skills-install, skills-plugin, setup-status, reindex, extract-attachments, embed, fingerprint, repair-store, verify-evidence, progress, claim, submit, release, ingest, classify, domains, tag, set-group, export, export-pst, export-mbox, verify, perf, restore");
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
