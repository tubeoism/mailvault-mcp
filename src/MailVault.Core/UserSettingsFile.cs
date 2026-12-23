using System.Text.Json;

namespace MailVault.Core;

/// <summary>
/// Location of the per-user settings file shared by the desktop app (which writes it) and the CLI / MCP server (which read
/// the workspace folder from it): <c>%LOCALAPPDATA%\mailvault-mcp\settings.json</c>. The folder can be redirected with the
/// <c>MAILVAULT_SETTINGS_DIR</c> environment variable (tests, first-run checks). Uninstalling never deletes it, so a later
/// install reuses the previous workspace.
/// </summary>
public sealed class UserSettingsFile(string folder, string? legacyFolder = null)
{
    public const string FolderName = "mailvault-mcp";
    public const string FileName = "settings.json";

    /// <summary>Folder used before the rename to Mail Vault MCP.</summary>
    public const string LegacyFolderName = "MailVault";

    public string Folder { get; } = folder;
    public string Path => System.IO.Path.Combine(Folder, FileName);
    public string? LegacyPath => legacyFolder is null ? null : System.IO.Path.Combine(legacyFolder, FileName);

    public static UserSettingsFile Current()
    {
        var overridden = Environment.GetEnvironmentVariable("MAILVAULT_SETTINGS_DIR");
        if (!string.IsNullOrWhiteSpace(overridden)) return new UserSettingsFile(overridden.Trim());
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new UserSettingsFile(System.IO.Path.Combine(local, FolderName), System.IO.Path.Combine(local, LegacyFolderName));
    }

    public bool Exists => File.Exists(Path);

    /// <summary>
    /// Adopts the settings file of the pre-rename app once: copies it to the new folder, then deletes the old file (and the
    /// old folder when nothing else is left in it). Returns true when a file was migrated.
    /// </summary>
    public bool MigrateLegacy()
    {
        if (Exists || LegacyPath is not { } old || !File.Exists(old)) return false;
        try
        {
            Directory.CreateDirectory(Folder);
            File.Copy(old, Path);
            File.Delete(old);
            RemoveEmptyLegacyFolder();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Removes the pre-rename folder if it is empty; a folder with anything in it is kept. Setup and updates call it, for a
    /// folder that could not be removed when its file was migrated.
    /// </summary>
    public void RemoveEmptyLegacyFolder()
    {
        try
        {
            if (Directory.Exists(legacyFolder) && !Directory.EnumerateFileSystemEntries(legacyFolder).Any()) Directory.Delete(legacyFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }   // tried again at the next update
    }

    /// <summary>
    /// The workspace folder saved by the desktop app (the pre-rename file is read when the app has not migrated it yet), or
    /// null when there is none (no file, unreadable, empty).
    /// </summary>
    public string? ReadWorkspaceFolder() =>
        ReadWorkspaceFolder(Path) ?? (Exists || LegacyPath is null ? null : ReadWorkspaceFolder(LegacyPath));

    /// <summary>
    /// Why the workspace folder cannot be read from an existing file (null = nothing wrong, or no file yet). Callers must not
    /// fall back to the default workspace then: they would open an empty archive beside the real one.
    /// </summary>
    public string? Problem()
    {
        var file = Exists || LegacyPath is null ? Path : LegacyPath;
        try
        {
            if (!File.Exists(file)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return "not a JSON object";
            return doc.RootElement.TryGetProperty("WorkspaceFolder", out _) && ReadWorkspaceFolder(file) is null ? "WorkspaceFolder is not a folder path" : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return ex.Message; }
    }

    private static string? ReadWorkspaceFolder(string file)
    {
        try
        {
            if (!File.Exists(file)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("WorkspaceFolder", out var p) && p.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(p.GetString())
                ? p.GetString()
                : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
