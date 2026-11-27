using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MailVault.Core.Agent;

public enum McpClientKind { ClaudeDesktop, ClaudeCode, Antigravity }

/// <summary>NotDetected = the tool is not installed; Missing = installed, no "mailvault-mcp" entry; Outdated = entry differs
/// (or the pre-rename "mailvault" entry is still there).</summary>
public enum McpInstallState { NotDetected, Missing, Outdated, UpToDate, Error }

/// <summary>The MCP server entry written into every client: <c>"mailvault-mcp": { "command": …, "args": [ … ] }</c>.</summary>
public sealed record McpServerSpec(string Command, IReadOnlyList<string> Args, string Name = McpServerSpec.DefaultName)
{
    public const string DefaultName = "mailvault-mcp";

    /// <summary>Entry name used before the rename to Mail Vault MCP (server <c>mailvault.exe mcp …</c>).</summary>
    public const string LegacyName = "mailvault";

    /// <summary>
    /// True for the entry the pre-rename app wrote: named <see cref="LegacyName"/>, command <c>…\mailvault.exe</c>, first
    /// argument <c>mcp</c>. Anything else under that name belongs to someone else and is never touched.
    /// </summary>
    public static bool IsLegacyEntry(JsonNode? entry)
    {
        if (entry is not JsonObject o || o["command"] is not JsonValue cmdNode || !cmdNode.TryGetValue<string>(out var cmd)) return false;
        string file;
        try { file = Path.GetFileName(cmd.Trim().Trim('"')); }
        catch (ArgumentException) { return false; }
        if (!string.Equals(file, "mailvault.exe", StringComparison.OrdinalIgnoreCase)) return false;
        var first = (o["args"] as JsonArray)?.FirstOrDefault() as JsonValue;
        return first is not null && first.TryGetValue<string>(out var a) && a == "mcp";
    }

    /// <param name="readOnly">Only the tools that never write (look-ups, search, status) are offered to the AI.</param>
    /// <param name="toolsets">Comma-separated tool groups (setup, curate…); null or empty = all.</param>
    /// <param name="client">Channel label passed as <c>--client</c> (see <see cref="AgentChannel"/>); set per tool by
    /// <see cref="McpClientInstaller.Install"/>.</param>
    public static McpServerSpec ForWorkspace(string exePath, string workspace, bool readOnly = false, string? toolsets = null, string? client = null)
    {
        List<string> args = ["mcp", "--workspace", workspace];
        if (!string.IsNullOrWhiteSpace(client)) args.AddRange(["--client", client]);
        if (!string.IsNullOrWhiteSpace(toolsets)) args.AddRange(["--toolsets", toolsets.Trim()]);
        if (readOnly) args.Add("--read-only");
        return new(exePath, args);
    }

    /// <summary>The same server, labelled for one tool (<c>--client claude-code</c> …); an existing label is replaced.</summary>
    public McpServerSpec ForClient(McpClientKind kind)
    {
        var args = Args.ToList();
        var i = args.IndexOf("--client");
        if (i >= 0) args.RemoveRange(i, Math.Min(2, args.Count - i));
        var at = args.Count >= 3 && args[1] == "--workspace" ? 3 : args.Count;
        args.InsertRange(at, ["--client", AgentChannel.For(kind)]);
        return this with { Args = args };
    }

    public JsonObject ToJson(bool withType = false)
    {
        var o = new JsonObject();
        if (withType) o["type"] = "stdio";
        o["command"] = Command;
        o["args"] = new JsonArray(Args.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray());
        return o;
    }

    /// <summary>Same command (path compared case-insensitively) and the same arguments; other keys (env, type…) are ignored.</summary>
    public bool Matches(JsonNode? entry)
    {
        if (entry is not JsonObject o) return false;
        var cmd = o["command"]?.GetValue<string>();
        if (cmd is null || !SamePath(cmd, Command)) return false;
        var args = (o["args"] as JsonArray)?.Select(a => a?.GetValue<string>() ?? "").ToList() ?? [];
        return args.Count == Args.Count && args.Zip(Args).All(p => p.First == p.Second || (LooksLikePath(p.Second) && SamePath(p.First, p.Second)));
    }

    /// <summary>Same entry except for the <c>--client</c> label (entries written before channels were recorded).</summary>
    public bool MatchesIgnoringClient(JsonNode? entry)
    {
        if (entry is not JsonObject o) return false;
        var copy = o.DeepClone().AsObject();
        if (copy["args"] is JsonArray a)
        {
            var list = a.Select(x => x?.GetValue<string>() ?? "").ToList();
            var i = list.IndexOf("--client");
            if (i >= 0) list.RemoveRange(i, Math.Min(2, list.Count - i));
            copy["args"] = new JsonArray(list.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
        }
        var bare = Args.ToList();
        var j = bare.IndexOf("--client");
        if (j >= 0) bare.RemoveRange(j, Math.Min(2, bare.Count - j));
        return (this with { Args = bare }).Matches(copy);
    }

    private static bool LooksLikePath(string s) => s.Contains('\\') || s.Contains('/');

    private static bool SamePath(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
    }
}

public sealed record McpConfigFile(string Path, McpInstallState State, string? Detail = null);

public sealed record McpClientStatus(McpClientKind Kind, string Name, McpInstallState State, IReadOnlyList<McpConfigFile> Files, string? Detail = null);

public sealed record McpInstallResult(McpClientKind Kind, bool Changed, McpInstallState State, IReadOnlyList<string> Written,
    IReadOnlyList<string> Backups, string? Error = null);

/// <summary>Where the clients keep their configuration (injectable for tests).</summary>
public sealed record McpClientPaths(string AppData, string LocalAppData, string UserProfile, string? ClaudeCli)
{
    public static McpClientPaths Current()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new McpClientPaths(appData, local, home, FindClaudeCli(home, appData));
    }

    private static string? FindClaudeCli(string home, string appData)
    {
        var candidates = new List<string> { Path.Combine(home, ".local", "bin", "claude.exe"), Path.Combine(appData, "npm", "claude.cmd") };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            candidates.Add(Path.Combine(dir.Trim(), "claude.exe"));
            candidates.Add(Path.Combine(dir.Trim(), "claude.cmd"));
        }
        return candidates.FirstOrDefault(File.Exists);
    }
}

/// <summary>
/// Adds the Mail Vault MCP server to Claude Desktop, Claude Code and Antigravity IDE. Only the "mailvault-mcp" entry is touched
/// (plus the pre-rename "mailvault" entry, removed only when <see cref="McpServerSpec.IsLegacyEntry"/> recognises it):
/// an identical entry is left alone (file not rewritten), a different one is replaced, every other server and setting is kept.
/// Each file is backed up (<c>*.mailvault-backup-&lt;time&gt;</c>) before it is changed, and written atomically.
/// Unparseable files are never overwritten.
/// </summary>
public sealed class McpClientInstaller(McpClientPaths paths, Func<string, IReadOnlyList<string>, (int ExitCode, string Output)>? runCli = null)
{
    private static readonly JsonDocumentOptions ReadOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string DisplayName(McpClientKind k) => k switch
    {
        McpClientKind.ClaudeDesktop => "Claude Desktop",
        McpClientKind.ClaudeCode => "Claude Code",
        _ => "Antigravity IDE",
    };

    // ------------------------------------------------------------------ config locations
    /// <summary>Config files used by a client (empty = the client is not installed).</summary>
    public IReadOnlyList<string> ConfigFiles(McpClientKind kind)
    {
        switch (kind)
        {
            case McpClientKind.ClaudeDesktop:
            {
                // Current builds keep their data in %LOCALAPPDATA%\Claude-Data\claude_<package id>\. Older ones used
                // %APPDATA%\Claude (classic installer) or the MSIX package's virtualised LocalCache\Roaming\Claude; once the data
                // has moved, those folders only hold a ".user-data-left.*" marker and are no longer read, so they are skipped.
                var files = new List<string>();
                var data = Path.Combine(paths.LocalAppData, "Claude-Data");
                if (Directory.Exists(data))
                    files.AddRange(Directory.GetDirectories(data, "claude_*").Select(d => Path.Combine(d, "claude_desktop_config.json")));
                var legacy = new List<string> { Path.Combine(paths.AppData, "Claude") };
                var packages = Path.Combine(paths.LocalAppData, "Packages");
                if (Directory.Exists(packages))
                    legacy.AddRange(Directory.GetDirectories(packages, "Claude_*").Select(p => Path.Combine(p, "LocalCache", "Roaming", "Claude")));
                files.AddRange(legacy.Where(d => Directory.Exists(d) && Directory.GetFiles(d, ".user-data-left*").Length == 0)
                    .Select(d => Path.Combine(d, "claude_desktop_config.json")));
                return files;
            }
            case McpClientKind.ClaudeCode:
            {
                var file = Path.Combine(paths.UserProfile, ".claude.json");
                return paths.ClaudeCli is not null || File.Exists(file) ? [file] : [];
            }
            default:
            {
                // Current Antigravity reads ~/.gemini/config/mcp_config.json; earlier builds used ~/.gemini/antigravity(-ide).
                var gemini = Path.Combine(paths.UserProfile, ".gemini");
                var legacy = new[] { "antigravity", "antigravity-ide" }.Select(d => Path.Combine(gemini, d)).Where(Directory.Exists).ToList();
                var config = Path.Combine(gemini, "config");
                if (legacy.Count == 0 && !Directory.Exists(config)) return [];
                return [Path.Combine(config, "mcp_config.json"), .. legacy.Select(d => Path.Combine(d, "mcp_config.json"))];
            }
        }
    }

    // ------------------------------------------------------------------ status
    public IReadOnlyList<McpClientStatus> Inspect(McpServerSpec spec) =>
        Enum.GetValues<McpClientKind>().Select(k => Inspect(k, spec)).ToList();

    public McpClientStatus Inspect(McpClientKind kind, McpServerSpec spec)
    {
        spec = spec.ForClient(kind);
        var files = ConfigFiles(kind);
        if (files.Count == 0) return new McpClientStatus(kind, DisplayName(kind), McpInstallState.NotDetected, []);
        var states = files.Select(f => InspectFile(f, spec)).ToList();
        return new McpClientStatus(kind, DisplayName(kind), Worst(states.Select(s => s.State)), states,
            states.FirstOrDefault(s => s.Detail is not null)?.Detail);
    }

    private static McpConfigFile InspectFile(string file, McpServerSpec spec)
    {
        if (!File.Exists(file)) return new McpConfigFile(file, McpInstallState.Missing);
        var (root, error) = Read(file);
        if (root is null) return new McpConfigFile(file, McpInstallState.Error, error);
        var servers = root["mcpServers"] as JsonObject;
        var entry = servers?[spec.Name];
        if (HasLegacy(servers, spec)) return new McpConfigFile(file, McpInstallState.Outdated, "legacy \"mailvault\" entry");
        return new McpConfigFile(file, entry is null ? McpInstallState.Missing : spec.Matches(entry) ? McpInstallState.UpToDate : McpInstallState.Outdated);
    }

    private static bool HasLegacy(JsonObject? servers, McpServerSpec spec) =>
        spec.Name != McpServerSpec.LegacyName && servers is not null && McpServerSpec.IsLegacyEntry(servers[McpServerSpec.LegacyName]);

    /// <summary>
    /// True when the client's "mailvault-mcp" entry is this server for this workspace but has no (or another) --client
    /// label: written before channels were recorded. The app relabels it at start-up.
    /// </summary>
    public bool NeedsClientLabel(McpClientKind kind, McpServerSpec spec)
    {
        var labelled = spec.ForClient(kind);
        return ConfigFiles(kind).Any(f => File.Exists(f) && Read(f).Root is { } root
            && (root["mcpServers"] as JsonObject)?[spec.Name] is { } entry
            && !labelled.Matches(entry) && labelled.MatchesIgnoringClient(entry));
    }

    /// <summary>True when a client still has the pre-rename "mailvault" entry (the app migrates it at start-up).</summary>
    public bool HasLegacyEntry(McpClientKind kind, McpServerSpec spec) =>
        ConfigFiles(kind).Any(f => File.Exists(f) && Read(f).Root is { } root && HasLegacy(root["mcpServers"] as JsonObject, spec));

    private static McpInstallState Worst(IEnumerable<McpInstallState> states)
    {
        var list = states.ToList();
        if (list.Contains(McpInstallState.Error)) return McpInstallState.Error;
        if (list.Contains(McpInstallState.Outdated)) return McpInstallState.Outdated;
        if (list.Contains(McpInstallState.Missing)) return McpInstallState.Missing;
        return list.Count == 0 ? McpInstallState.NotDetected : McpInstallState.UpToDate;
    }

    // ------------------------------------------------------------------ install
    public IReadOnlyList<McpInstallResult> InstallAll(McpServerSpec spec) =>
        Enum.GetValues<McpClientKind>().Where(k => ConfigFiles(k).Count > 0).Select(k => Install(k, spec)).ToList();

    public McpInstallResult Install(McpClientKind kind, McpServerSpec spec)
    {
        spec = spec.ForClient(kind);
        var files = ConfigFiles(kind);
        if (files.Count == 0) return new McpInstallResult(kind, false, McpInstallState.NotDetected, [], [], $"{DisplayName(kind)} is not installed.");
        if (kind == McpClientKind.ClaudeCode && paths.ClaudeCli is not null) return InstallWithClaudeCli(spec, files[0]);

        var written = new List<string>();
        var backups = new List<string>();
        foreach (var f in files)
        {
            var r = UpsertFile(f, spec, withType: kind == McpClientKind.ClaudeCode);
            if (r.Error is not null)
                return new McpInstallResult(kind, written.Count > 0, McpInstallState.Error, written, backups, r.Error);
            if (r.Written) written.Add(f);
            if (r.Backup is not null) backups.Add(r.Backup);
        }
        return new McpInstallResult(kind, written.Count > 0, McpInstallState.UpToDate, written, backups);
    }

    /// <summary>Claude Code: let its own CLI write ~/.claude.json (the file is large and rewritten by running sessions).</summary>
    private McpInstallResult InstallWithClaudeCli(McpServerSpec spec, string file)
    {
        var state = InspectFile(file, spec).State;
        if (state == McpInstallState.UpToDate) return new McpInstallResult(McpClientKind.ClaudeCode, false, state, [], []);
        var run = runCli ?? RunProcess;
        var (root, _) = File.Exists(file) ? Read(file) : (null, null);
        var servers = root?["mcpServers"] as JsonObject;
        if (HasLegacy(servers, spec))
            run(paths.ClaudeCli!, ["mcp", "remove", McpServerSpec.LegacyName, "--scope", "user"]);
        if (servers?[spec.Name] is { } current && spec.Matches(current))
            return new McpInstallResult(McpClientKind.ClaudeCode, true, McpInstallState.UpToDate, [file], []);
        if (servers?[spec.Name] is not null)
            run(paths.ClaudeCli!, ["mcp", "remove", spec.Name, "--scope", "user"]);
        var json = spec.ToJson(withType: true).ToJsonString();
        var (code, output) = run(paths.ClaudeCli!, ["mcp", "add-json", spec.Name, json, "--scope", "user"]);
        if (code != 0)
            return new McpInstallResult(McpClientKind.ClaudeCode, false, McpInstallState.Error, [], [], "claude mcp add-json: " + output.Trim());
        return new McpInstallResult(McpClientKind.ClaudeCode, true, McpInstallState.UpToDate, [file], []);
    }

    private static (int, string) RunProcess(string exe, IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start " + exe);
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(60_000)) { try { p.Kill(true); } catch (InvalidOperationException) { } return (-1, "timeout"); }
        return (p.ExitCode, stdout.Result + stderr.Result);
    }

    private sealed record FileResult(bool Written, string? Backup, string? Error);

    private static FileResult UpsertFile(string file, McpServerSpec spec, bool withType)
    {
        JsonObject root;
        if (File.Exists(file))
        {
            var (r, error) = Read(file);
            if (r is null) return new FileResult(false, null, $"{file}: {error} — not changed.");
            root = r;
        }
        else root = new JsonObject();

        if (root["mcpServers"] is not JsonObject servers)
        {
            if (root["mcpServers"] is not null) return new FileResult(false, null, $"{file}: \"mcpServers\" is not an object — not changed.");
            root["mcpServers"] = servers = new JsonObject();
        }
        bool legacy = HasLegacy(servers, spec);
        if (spec.Matches(servers[spec.Name]) && !legacy) return new FileResult(false, null, null);   // identical: leave the file alone
        if (!spec.Matches(servers[spec.Name])) servers[spec.Name] = spec.ToJson(withType);
        if (legacy) servers.Remove(McpServerSpec.LegacyName);

        string? backup = null;
        if (File.Exists(file) && new FileInfo(file).Length > 0)
        {
            backup = $"{file}.mailvault-backup-{DateTime.Now:yyyyMMdd-HHmmss}";
            File.Copy(file, backup, overwrite: true);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var tmp = file + ".mailvault-tmp";
        File.WriteAllText(tmp, root.ToJsonString(WriteOptions), new UTF8Encoding(false));
        File.Move(tmp, file, overwrite: true);
        return new FileResult(true, backup, null);
    }

    private static (JsonObject? Root, string? Error) Read(string file)
    {
        try
        {
            var text = File.ReadAllText(file);
            if (string.IsNullOrWhiteSpace(text)) return (new JsonObject(), null);
            return JsonNode.Parse(text, documentOptions: ReadOptions) is JsonObject o ? (o, null) : (null, "not a JSON object");
        }
        catch (JsonException ex) { return (null, "invalid JSON: " + ex.Message); }
        catch (IOException ex) { return (null, ex.Message); }
        catch (UnauthorizedAccessException ex) { return (null, ex.Message); }
    }
}
