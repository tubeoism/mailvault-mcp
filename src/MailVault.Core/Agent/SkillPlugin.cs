using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MailVault.Core.Agent;

/// <param name="ZipPath">The same plugin as one archive (<c>mailvault/.claude-plugin/plugin.json</c> …) for Customize › Plugins ›
/// Upload plugin in the Claude desktop app / claude.ai.</param>
public sealed record PluginExportResult(string MarketplaceRoot, string PluginFolder, IReadOnlyList<string> Written, string? Error = null,
    string? ZipPath = null)
{
    public bool Changed => Written.Count > 0;

    /// <summary>Claude Code commands that add the local marketplace and install the plugin.</summary>
    public IReadOnlyList<string> InstallCommands =>
    [
        $"claude plugin marketplace add \"{MarketplaceRoot}\"",
        $"claude plugin install {SkillPlugin.PluginName}@{SkillPlugin.MarketplaceName}",
    ];
}

/// <summary>
/// Packs every guided skill and the <c>mailvault-mcp</c> server into one Claude plugin, inside a local marketplace:
/// <code>
/// &lt;root&gt;/.claude-plugin/marketplace.json        "mailvault-local" → ./mailvault
/// &lt;root&gt;/mailvault/.claude-plugin/plugin.json   name, description, version (the VERSION file, via the assembly version)
/// &lt;root&gt;/mailvault/.mcp.json                    { "mcpServers": { "mailvault-mcp": … } }  (from <see cref="McpServerSpec.ForWorkspace"/>)
/// &lt;root&gt;/mailvault/skills/&lt;name&gt;/…            the embedded skills (<see cref="SkillCatalog"/>)
/// &lt;root&gt;/mailvault.zip                          the plugin folder as one archive, to upload in the Claude desktop app
/// </code>
/// Only the <c>mailvault</c> plugin folder and the <c>mailvault</c> entry of marketplace.json are written: other
/// files in the folder and other plugins listed in the marketplace are kept; an unparseable marketplace.json is never
/// overwritten. Identical files are not rewritten.
/// </summary>
public static class SkillPlugin
{
    public const string PluginName = "mailvault";
    public const string MarketplaceName = "mailvault-local";
    public const string ManifestDir = ".claude-plugin";
    public const string Description =
        "Mail Vault: guided skills (start, onboarding, curate, research, evidence, profile, cleanup) and the local mailvault-mcp server for the Outlook email archive.";

    private static readonly JsonDocumentOptions ReadOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Product version (the repository's VERSION file, compiled into the assembly), without build metadata.</summary>
    public static string CurrentVersion()
    {
        var v = typeof(SkillPlugin).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? typeof(SkillPlugin).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        var plus = v.IndexOf('+');
        return plus < 0 ? v : v[..plus];
    }

    /// <summary>The files of the plugin folder: relative path (forward slashes) → content.</summary>
    public static SortedDictionary<string, string> PluginFiles(IReadOnlyList<SkillDoc> skills, McpServerSpec? server, string version)
    {
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var manifest = new JsonObject
        {
            ["name"] = PluginName,
            ["version"] = version,
            ["description"] = Description,
            ["author"] = new JsonObject { ["name"] = "Mail Vault" },
            ["keywords"] = new JsonArray("email", "outlook", "pst", "archive", "mcp"),
        };
        files[$"{ManifestDir}/plugin.json"] = Json(manifest);
        if (server is not null)
            files[".mcp.json"] = Json(new JsonObject { ["mcpServers"] = new JsonObject { [server.Name] = server.ToJson() } });
        foreach (var s in skills)
        {
            if (!s.Name.StartsWith(SkillInstaller.NamePrefix, StringComparison.Ordinal)) throw new InvalidOperationException($"Refusing to pack skill '{s.Name}'.");
            foreach (var (rel, text) in s.Files) files[$"skills/{s.Name}/{rel}"] = text;
        }
        return files;
    }

    public static PluginExportResult Export(string root, IReadOnlyList<SkillDoc> skills, McpServerSpec? server, string? version = null)
    {
        root = Path.GetFullPath(root);
        var pluginFolder = Path.Combine(root, PluginName);
        var written = new List<string>();
        try
        {
            version ??= CurrentVersion();
            var files = PluginFiles(skills, server, version);

            // marketplace.json first: if someone else's file cannot be read, nothing is written.
            var marketFile = Path.Combine(root, ManifestDir, "marketplace.json");
            var market = MergeMarketplace(marketFile, version);

            // The plugin folder: only ever one that is ours (or new).
            var ownManifest = Path.Combine(pluginFolder, ManifestDir, "plugin.json");
            if (Directory.Exists(pluginFolder) && Directory.EnumerateFileSystemEntries(pluginFolder).Any() && !IsOurPlugin(ownManifest))
                throw new InvalidOperationException($"'{pluginFolder}' exists and is not the Mail Vault plugin; it was left untouched.");
            if (Directory.Exists(pluginFolder))
                foreach (var stale in Directory.GetFiles(pluginFolder, "*", SearchOption.AllDirectories)
                             .Where(f => !files.ContainsKey(Rel(pluginFolder, f))))
                {
                    File.Delete(stale);
                    written.Add(stale);
                }
            foreach (var (rel, text) in files)
                if (WriteIfChanged(Path.Combine(pluginFolder, rel.Replace('/', Path.DirectorySeparatorChar)), text))
                    written.Add(Path.Combine(pluginFolder, rel));
            if (WriteIfChanged(marketFile, market)) written.Add(marketFile);
            var zip = Path.Combine(root, PluginName + ".zip");
            if (WriteIfChanged(zip, Zip(files))) written.Add(zip);
            return new PluginExportResult(root, pluginFolder, written, ZipPath: zip);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            return new PluginExportResult(root, pluginFolder, written, ex.Message);
        }
    }

    /// <summary>marketplace.json with the <c>mailvault</c> entry added or replaced; every other key and plugin entry is kept.</summary>
    private static string MergeMarketplace(string file, string version)
    {
        JsonObject doc;
        if (File.Exists(file))
        {
            JsonNode? parsed;
            try { parsed = JsonNode.Parse(File.ReadAllText(file), documentOptions: ReadOptions); }
            catch (JsonException ex) { throw new InvalidOperationException($"'{file}' is not valid JSON and was left untouched: {ex.Message}"); }
            doc = parsed as JsonObject ?? throw new InvalidOperationException($"'{file}' is not a JSON object and was left untouched.");
        }
        else doc = new JsonObject();

        doc["name"] ??= MarketplaceName;
        doc["owner"] ??= new JsonObject { ["name"] = "Mail Vault" };
        if (doc["metadata"] is null) doc["metadata"] = new JsonObject { ["description"] = "Local Mail Vault plugin, generated by the Mail Vault app." };
        var plugins = doc["plugins"] as JsonArray;
        if (plugins is null) doc["plugins"] = plugins = new JsonArray();
        var entry = new JsonObject
        {
            ["name"] = PluginName,
            ["source"] = "./" + PluginName,
            ["description"] = Description,
            ["version"] = version,
        };
        var at = plugins.Select((p, i) => (p, i)).FirstOrDefault(x => (x.p as JsonObject)?["name"]?.GetValue<string>() == PluginName);
        if (at.p is not null) plugins[at.i] = entry;
        else plugins.Add(entry);
        return Json(doc);
    }

    /// <summary>
    /// The plugin as a zip with one top-level <c>mailvault/</c> folder (the layout Upload plugin accepts). Entries are sorted
    /// and dated at a fixed time, so the same plugin always gives the same bytes. No top-level <c>bin/</c> (claude.ai refuses it).
    /// </summary>
    public static byte[] Zip(IReadOnlyDictionary<string, string> files)
    {
        var stamp = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (rel, text) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
            {
                var entry = archive.CreateEntry($"{PluginName}/{rel}", CompressionLevel.Optimal);
                entry.LastWriteTime = stamp;
                using var s = entry.Open();
                var bytes = new UTF8Encoding(false).GetBytes(text);
                s.Write(bytes, 0, bytes.Length);
            }
        return ms.ToArray();
    }

    private static bool WriteIfChanged(string path, byte[] bytes)
    {
        if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, path, overwrite: true);
        return true;
    }

    private static bool IsOurPlugin(string manifest)
    {
        try { return File.Exists(manifest) && JsonNode.Parse(File.ReadAllText(manifest), documentOptions: ReadOptions)?["name"]?.GetValue<string>() == PluginName; }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException) { return false; }
    }

    private static bool WriteIfChanged(string path, string text)
    {
        if (File.Exists(path) && File.ReadAllText(path).Replace("\r\n", "\n") == text) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
        return true;
    }

    private static string Json(JsonNode node) => node.ToJsonString(WriteOptions).Replace("\r\n", "\n") + "\n";

    private static string Rel(string root, string file) => Path.GetRelativePath(root, file).Replace('\\', '/');
}
