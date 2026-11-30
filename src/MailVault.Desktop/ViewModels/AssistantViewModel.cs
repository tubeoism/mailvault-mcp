using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailVault.Core.Agent;
using MailVault.Desktop.Services;

namespace MailVault.Desktop.ViewModels;

/// <summary>One AI client (Claude Desktop, Claude Code, Antigravity) and whether the Mail Vault MCP server is configured in it.</summary>
public sealed partial class McpClientRow : ObservableObject
{
    public required McpClientKind Kind { get; init; }
    public required string Name { get; init; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StateText), nameof(CanInstall), nameof(ActionText), nameof(IsOk))]
    public partial McpInstallState State { get; set; }
    [ObservableProperty] public partial string Files { get; set; } = "";
    [ObservableProperty] public partial string? Detail { get; set; }

    public string StateText => Loc.T("Mcp.State." + State);
    public bool IsOk => State == McpInstallState.UpToDate;
    public bool CanInstall => State is McpInstallState.Missing or McpInstallState.Outdated or McpInstallState.Error;
    public string ActionText => Loc.T(State == McpInstallState.Outdated ? "Mcp.Update" : "Mcp.Install");
}

/// <summary>One guided skill and its state in Claude Code.</summary>
public sealed partial class SkillRow : ObservableObject
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StateText), nameof(IsOk))] public partial McpInstallState State { get; set; }
    public string StateText => Loc.T("Skill.State." + State);
    public bool IsOk => State == McpInstallState.UpToDate;
}

/// <summary>
/// AI assistant page: connects the local "mailvault-mcp" MCP server to Claude Desktop, Claude Code and Antigravity, installs the
/// guided skills, and chooses between the full and the read-only (look-up only) server.
/// </summary>
public sealed partial class AssistantViewModel : ObservableObject
{
    private readonly AppState _state;
    private readonly IUiDialogs _ui;
    private readonly McpClientInstaller _mcp = new(McpClientPaths.Current());
    private readonly SkillInstaller _skills = SkillInstaller.Current();

    public ObservableCollection<McpClientRow> McpClients { get; } = [];
    public ObservableCollection<SkillRow> Skills { get; } = [];

    [ObservableProperty] public partial string McpStatus { get; set; } = "";
    [ObservableProperty] public partial bool ReadOnly { get; set; }
    [ObservableProperty] public partial string SkillsStatus { get; set; } = "";

    public AssistantViewModel(AppState state, IUiDialogs ui)
    {
        _state = state;
        _ui = ui;
        ReadOnly = state.Settings.McpReadOnly;
        foreach (var k in Enum.GetValues<McpClientKind>())
            McpClients.Add(new McpClientRow { Kind = k, Name = McpClientInstaller.DisplayName(k) });
        foreach (var s in _skills.Skills)
            Skills.Add(new SkillRow { Name = s.Name, Description = s.Description });
        state.WorkspaceChanged += Refresh;
        Refresh();
    }

    private string WorkspaceFolder => _state.Workspace.Root;

    /// <summary>mailvault-mcp.exe next to the app (installed), or the CLI build output when running from source.</summary>
    public static string? McpExePath { get; } = FindMcpExe();

    private static string? FindMcpExe()
    {
        var installed = Path.Combine(AppContext.BaseDirectory, McpExeName);
        if (File.Exists(installed)) return installed;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var cli = Path.Combine(dir.FullName, "src", "MailVault.Cli", "bin");
            if (!Directory.Exists(cli)) continue;
            return Directory.GetFiles(cli, McpExeName, SearchOption.AllDirectories)
                .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        }
        return null;
    }

    public const string McpExeName = "mailvault-mcp.exe";

    public bool HasMcpExe => McpExePath is not null;

    /// <summary>
    /// Re-points the AI tools that already have a Mail Vault entry (current or pre-rename) at this app's server and the open
    /// workspace. Tools without an entry are left alone. With <paramref name="legacyOnly"/> (start-up) only tools that still
    /// have the pre-rename "mailvault" entry, or an entry without its --client label, are updated. Returns the tools changed.
    /// </summary>
    public IReadOnlyList<string> UpdateInstalledEntries(bool legacyOnly = false)
    {
        if (McpSpec is not { } spec) return [];
        var changed = new List<string>();
        foreach (var kind in Enum.GetValues<McpClientKind>())
        {
            var due = legacyOnly ? _mcp.HasLegacyEntry(kind, spec) || _mcp.NeedsClientLabel(kind, spec) : _mcp.Inspect(kind, spec).State == McpInstallState.Outdated;
            if (!due) continue;
            try
            {
                var r = _mcp.Install(kind, spec);
                if (r.Changed && r.Error is null) changed.Add(McpClientInstaller.DisplayName(kind));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                _state.Workspace.Log("mcp", $"update {kind}: {ex.Message}");
            }
        }
        Refresh();
        return changed;
    }

    private McpServerSpec? McpSpec => McpExePath is null ? null : McpServerSpec.ForWorkspace(McpExePath, WorkspaceFolder, ReadOnly);

    public string McpConfigSnippet => McpSpec is { } spec
        ? new System.Text.Json.Nodes.JsonObject { ["mcpServers"] = new System.Text.Json.Nodes.JsonObject { [spec.Name] = spec.ToJson() } }
            .ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true })
        : "";

    partial void OnReadOnlyChanged(bool value)
    {
        _state.Settings.McpReadOnly = value;
        _state.Settings.Save();
        Refresh();
    }

    [RelayCommand]
    private void Refresh()
    {
        if (McpSpec is not { } spec) McpStatus = Loc.T("Mcp.NoExe");
        else
        {
            foreach (var row in McpClients)
            {
                var st = _mcp.Inspect(row.Kind, spec);
                row.State = st.State;
                row.Detail = st.Detail;
                row.Files = string.Join("\n", st.Files.Select(f => $"{f.Path} — {Loc.T("Mcp.State." + f.State)}"));
            }
            McpStatus = Loc.F("Mcp.Command", McpExePath!, WorkspaceFolder) + (ReadOnly ? " · " + Loc.T("Assistant.ReadOnlyOn") : "");
        }
        var status = _skills.Inspect().ToDictionary(s => s.Name);
        foreach (var row in Skills)
            row.State = status.TryGetValue(row.Name, out var st) ? st.State : McpInstallState.Missing;
        SkillsStatus = Loc.F("Skill.Folder", _skills.SkillsRoot);
        OnPropertyChanged(nameof(McpConfigSnippet));
    }

    [RelayCommand]
    private void InstallMcp(McpClientRow? row)
    {
        if (row is null || McpSpec is not { } spec) return;
        Report([_mcp.Install(row.Kind, spec)]);
    }

    [RelayCommand]
    private void InstallAllMcp()
    {
        if (McpSpec is not { } spec) return;
        var results = _mcp.InstallAll(spec);
        if (results.Count == 0) { _ui.Info("", Loc.T("Mcp.NoClients")); return; }
        Report(results);
    }

    private void Report(IReadOnlyList<McpInstallResult> results)
    {
        Refresh();
        var errors = results.Where(r => r.Error is not null).ToList();
        if (errors.Count > 0)
        {
            _ui.Error(Loc.T("Mcp.Title"), string.Join("\n\n", errors.Select(r => $"{McpClientInstaller.DisplayName(r.Kind)}: {r.Error}")));
            return;
        }
        var changed = results.Where(r => r.Changed).Select(r => McpClientInstaller.DisplayName(r.Kind)).ToList();
        _ui.Info("", changed.Count == 0 ? Loc.T("Mcp.AlreadyUpToDate") : Loc.F("Mcp.Installed", string.Join(", ", changed)));
    }

    [RelayCommand]
    private void CopyMcpConfig()
    {
        System.Windows.Clipboard.SetText(McpConfigSnippet);
        _ui.Info("", Loc.T("Ai.McpCopied"));
    }

    [RelayCommand]
    private void InstallSkills()
    {
        var r = _skills.InstallClaudeCode();
        Refresh();
        if (r.Error is not null) { _ui.Error(Loc.T("Skill.Title"), r.Error); return; }
        _ui.Info("", r.Changed ? Loc.F("Skill.Installed", r.Written.Count) : Loc.T("Skill.UpToDate"));
    }

    [RelayCommand]
    private void ExportSkills()
    {
        var folder = Path.Combine(_state.Workspace.OutputRoot, "Skills");
        try
        {
            var files = _skills.ExportPackages(folder);
            _ui.Info("", Loc.F("Skill.Exported", files.Count, folder));
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _ui.Error(Loc.T("Skill.Title"), ex.Message);
        }
    }

    /// <summary>One plugin (every skill + the MCP server for this workspace) in Output\Plugin; the install commands are copied.</summary>
    [RelayCommand]
    private void ExportPlugin()
    {
        var folder = Path.Combine(_state.Workspace.OutputRoot, "Plugin");
        var r = _skills.ExportPlugin(folder, McpSpec);
        if (r.Error is not null) { _ui.Error(Loc.T("Skill.Title"), r.Error); return; }
        var commands = string.Join("\n", r.InstallCommands);
        try { System.Windows.Clipboard.SetText(commands); }
        catch (System.Runtime.InteropServices.COMException) { }
        _ui.Info("", Loc.F("Skill.PluginExported", r.PluginFolder, commands, r.ZipPath ?? "") + (McpSpec is null ? "\n\n" + Loc.T("Skill.PluginNoMcp") : ""));
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{r.MarketplaceRoot}\"") { UseShellExecute = true });
    }

    [RelayCommand]
    private void CopyStarter()
    {
        System.Windows.Clipboard.SetText(Loc.T("Assistant.StarterText"));
        _ui.Info("", Loc.T("Assistant.StarterCopied"));
    }
}
