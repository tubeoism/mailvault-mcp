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

    private static UserSettingsFile File => UserSettingsFile.Current();

    public static AppSettings Load()
    {
        var file = File;
        file.MigrateLegacy();
        try
        {
            if (file.Exists)
                return JsonSerializer.Deserialize<AppSettings>(System.IO.File.ReadAllText(file.Path)) ?? new AppSettings();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return new AppSettings(); }
        return new AppSettings { IsFirstRun = true };
    }

    /// <summary>Writes the settings (older files with API keys or a threshold are rewritten without them).</summary>
    public void Save()
    {
        var file = File;
        Directory.CreateDirectory(file.Folder);
        var tmp = file.Path + ".tmp";
        System.IO.File.WriteAllText(tmp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        System.IO.File.Move(tmp, file.Path, overwrite: true);
        IsFirstRun = false;
    }
}
