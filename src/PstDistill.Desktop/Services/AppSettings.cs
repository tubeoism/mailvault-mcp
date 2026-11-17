using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PstDistill.Core;
using PstDistill.Core.Analysis;

namespace PstDistill.Desktop.Services;

/// <summary>User settings in %LOCALAPPDATA%\PstDistill\settings.json. API keys are encrypted with Windows DPAPI (CurrentUser).</summary>
public sealed class AppSettings
{
    public string SourceFolder { get; set; } = Workspace.DefaultSourceFolder;
    public string WorkspaceFolder { get; set; } = Workspace.DefaultRoot;
    public List<string> ExcludedSources { get; set; } = ["Calendar Items.pst"];
    public AiProvider Provider { get; set; } = AiProvider.Claude;
    public string Model { get; set; } = AiProviderSettings.DefaultModel(AiProvider.Claude);
    public string? Endpoint { get; set; }
    public Dictionary<string, string> ProtectedApiKeys { get; set; } = [];
    public int Threshold { get; set; } = 3;
    public int MaxParallel { get; set; } = 3;
    public decimal InputPricePerMTok { get; set; } = 4.00m;
    public decimal OutputPricePerMTok { get; set; } = 20.00m;
    public string Language { get; set; } = "vi";
    public ThemeMode Theme { get; set; } = ThemeMode.System;

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("PstDistill.ApiKey.v1");
    public static string SettingsPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PstDistill", "settings.json");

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

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }

    public string? GetApiKey(AiProvider p)
    {
        if (!ProtectedApiKeys.TryGetValue(p.ToString(), out var b64) || string.IsNullOrEmpty(b64)) return null;
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(b64), Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { return null; }
    }

    public void SetApiKey(AiProvider p, string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) { ProtectedApiKeys.Remove(p.ToString()); return; }
        var enc = ProtectedData.Protect(Encoding.UTF8.GetBytes(key.Trim()), Entropy, DataProtectionScope.CurrentUser);
        ProtectedApiKeys[p.ToString()] = Convert.ToBase64String(enc);
    }

    public AiProviderSettings ToProviderSettings() => new()
    {
        Provider = Provider, Model = Model, Endpoint = Endpoint, ApiKey = GetApiKey(Provider), Threshold = Threshold,
        MaxParallel = MaxParallel, InputPricePerMTok = InputPricePerMTok, OutputPricePerMTok = OutputPricePerMTok,
    };
}
