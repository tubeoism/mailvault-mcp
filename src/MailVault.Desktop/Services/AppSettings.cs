using System.IO;
using System.Text.Json;
using MailVault.Core;

namespace MailVault.Desktop.Services;

/// <summary>User settings in %LOCALAPPDATA%\MailVault\settings.json. (AI runs in Claude through MCP: no API keys are stored.)</summary>
public sealed class AppSettings
{
    public string SourceFolder { get; set; } = Workspace.DefaultSourceFolder;
    public string WorkspaceFolder { get; set; } = Workspace.DefaultRoot;
    public List<string> ExcludedSources { get; set; } = ["Calendar Items.pst"];
    public int Threshold { get; set; } = 3;
    public string Language { get; set; } = "vi";
    public ThemeMode Theme { get; set; } = ThemeMode.System;
    /// <summary>Register the MCP server in read-only mode (the AI can look things up but not change anything).</summary>
    public bool McpReadOnly { get; set; }

    public static string SettingsPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MailVault", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath)) ?? new AppSettings();
        }
        catch (Exception ex) when (ex is IOException or JsonException) { }
        return new AppSettings();
    }

    /// <summary>Writes the settings (older files with API keys are rewritten without them).</summary>
    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }
}
