using System.IO;
using System.Text.Json;
using MailVault.Core;

namespace MailVault.Desktop.Services;

/// <summary>
/// User settings in <c>%LOCALAPPDATA%\mailvault-mcp\settings.json</c> (see <see cref="UserSettingsFile"/>; the CLI/MCP server
/// reads the workspace folder from the same file). AI runs in Claude through MCP: no API keys are stored. The KEEP threshold
/// lives in the workspace database (<c>ai.threshold</c>), not here.
/// </summary>
public sealed class AppSettings
{
    /// <summary>Earlier versions: one source folder. Moved into the workspace's source list on start, then cleared.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceFolder { get; set; }
    public string WorkspaceFolder { get; set; } = Workspace.DefaultRoot;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? ExcludedSources { get; set; }
    public string Language { get; set; } = "vi";
    public ThemeMode Theme { get; set; } = ThemeMode.System;
    /// <summary>Register the MCP server in read-only mode (the AI can look things up but not change anything).</summary>
    public bool McpReadOnly { get; set; }
    /// <summary>Closing or minimising the window keeps the app running in the notification area (tray).</summary>
    public bool MinimizeToTray { get; set; }
    /// <summary>Stable = final GitHub releases only; Beta = pre-releases too.</summary>
    public UpdateChannel UpdateChannel { get; set; } = UpdateChannel.Stable;
    /// <summary>Download new versions in the background and install on exit (default), only say they exist, or never check.</summary>
    public UpdateMode UpdateMode { get; set; } = UpdateMode.Auto;
    /// <summary>Downloaded version whose banner the user hid (a newer one shows again).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DismissedUpdateVersion { get; set; }
    /// <summary>
    /// The update package on disk and the channel it was downloaded from: a Beta package left there must not be installed after
    /// the user went back to Stable (see <see cref="UpdateRules.IsFromChannel"/>).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DownloadedUpdateVersion { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public UpdateChannel? DownloadedUpdateChannel { get; set; }
    /// <summary>The user chose to keep the copy installed by the earlier (Inno Setup) installer: do not ask again.</summary>
    public bool KeepLegacyInstall { get; set; }

    /// <summary>True when no settings file existed (first start on this computer): the app asks for the workspace folder.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsFirstRun { get; private set; }

    /// <summary>Set when the file exists but cannot be opened (locked, no access): the app says so and stops, changing nothing.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? CannotOpen { get; private set; }

    /// <summary>The file was damaged and did not give the workspace folder: the user must choose it again, never a silent default.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool WorkspaceLost { get; private set; }

    /// <summary>Something in the file could not be read and went back to its default. The file is kept when it is next written.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool WasDamaged { get; private set; }

    private static UserSettingsFile File => UserSettingsFile.Current();

    public static AppSettings Load()
    {
        var file = File;
        file.MigrateLegacy();
        if (!file.Exists) return new AppSettings { IsFirstRun = true };
        string text;
        for (var attempt = 1; ; attempt++)
        {
            try { text = System.IO.File.ReadAllText(file.Path); break; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 5) return new AppSettings { CannotOpen = ex.Message };
                Thread.Sleep(100);   // a virus scanner or a backup may hold it for a moment
            }
        }
        try
        {
            if (JsonSerializer.Deserialize<AppSettings>(text) is { } settings && !string.IsNullOrWhiteSpace(settings.WorkspaceFolder)) return settings;
        }
        catch (JsonException) { }
        return Salvage(text);
    }

    /// <summary>One bad value (or a hand edit) must not cost the others: every setting that can be read is kept.</summary>
    private static AppSettings Salvage(string text)
    {
        var settings = new AppSettings { WasDamaged = true, WorkspaceLost = true };
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return settings;
            foreach (var p in typeof(AppSettings).GetProperties().Where(p => p.SetMethod is { IsPublic: true }))
            {
                if (!doc.RootElement.TryGetProperty(p.Name, out var value) || value.ValueKind == JsonValueKind.Null) continue;
                try { p.SetValue(settings, value.Deserialize(p.PropertyType)); }
                catch (JsonException) { continue; }
                if (p.Name == nameof(WorkspaceFolder)) settings.WorkspaceLost = string.IsNullOrWhiteSpace(settings.WorkspaceFolder);
            }
        }
        catch (JsonException) { }
        return settings;
    }

    /// <summary>Writes the settings (older files with API keys or a threshold are rewritten without them).</summary>
    public void Save()
    {
        var file = File;
        Directory.CreateDirectory(file.Folder);
        if (WasDamaged && file.Exists)
            System.IO.File.Copy(file.Path, Path.Combine(file.Folder, $"settings.damaged-{DateTime.Now:yyyyMMdd-HHmmss}.json"), overwrite: true);
        var tmp = file.Path + ".tmp";
        System.IO.File.WriteAllText(tmp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        System.IO.File.Move(tmp, file.Path, overwrite: true);
        IsFirstRun = WorkspaceLost = WasDamaged = false;
    }
}
