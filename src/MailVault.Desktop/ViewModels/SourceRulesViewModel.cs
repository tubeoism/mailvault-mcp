using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailVault.Core.Agent;
using MailVault.Core.Domain;
using MailVault.Core.Export;
using MailVault.Desktop.Services;

namespace MailVault.Desktop.ViewModels;

public sealed partial class SourceFileItem : ObservableObject
{
    public required string Path { get; init; }
    public string Name => System.IO.Path.GetFileName(Path);
    public required string SizeText { get; init; }
    [ObservableProperty] public partial bool Include { get; set; }
}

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

/// <summary>Step 1 — data sources, workspace, AI provider and classification rules.</summary>
public sealed partial class SourceRulesViewModel : ObservableObject
{
    private readonly AppState _state;
    private readonly IUiDialogs _ui;

    public ObservableCollection<SourceFileItem> SourceFiles { get; } = [];
    public ObservableCollection<InternalDomainRule> InternalDomains { get; } = [];
    public ObservableCollection<ClientDomainRule> ClientDomains { get; } = [];
    public ObservableCollection<ProjectRule> ProjectRules { get; } = [];

    public sealed record KindOption(ProjectKind Value, string Label);
    public sealed record RoleOption(string Value, string Label);

    public static IReadOnlyList<KindOption> ProjectKindOptions { get; } =
    [
        new(ProjectKind.Recurring, Loc.T("Rules.Kind.Recurring")),
        new(ProjectKind.OneOff, Loc.T("Rules.Kind.OneOff")),
        new(ProjectKind.Internal, Loc.T("Rules.Kind.Internal")),
    ];

    public static IReadOnlyList<RoleOption> PartyRoleOptions { get; } =
        PartyRoles.All.Select(r => new RoleOption(r, Loc.T("Rules.Role." + r))).ToList();

    /// <summary>Parties of the selected project (edited in the grid below the projects).</summary>
    public ObservableCollection<ProjectParty> SelectedProjectParties { get; } = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSelectedProject))] public partial ProjectRule? SelectedProject { get; set; }
    public bool HasSelectedProject => SelectedProject is not null;
    private bool _syncingParties;

    partial void OnSelectedProjectChanged(ProjectRule? value)
    {
        _syncingParties = true;
        SelectedProjectParties.Clear();
        if (value is not null) foreach (var x in value.Parties) SelectedProjectParties.Add(x);
        _syncingParties = false;
    }
    public ObservableCollection<InternalTopicRule> InternalTopics { get; } = [];
    public ObservableCollection<NeutralParticipantRule> Neutral { get; } = [];
    public DomainDiscoveryViewModel Discovery { get; }

    public ObservableCollection<McpClientRow> McpClients { get; } = [];
    private readonly McpClientInstaller _mcp = new(McpClientPaths.Current());

    [ObservableProperty] public partial string SourceFolder { get; set; }
    [ObservableProperty] public partial string WorkspaceFolder { get; set; }
    [ObservableProperty] public partial int Threshold { get; set; }
    [ObservableProperty] public partial bool IsDirty { get; set; }

    public string SelectedSourcesText => Loc.F("Src.SelectedCount", SourceFiles.Count(f => f.Include), SourceFiles.Count);

    public string McpConfigSnippet =>
        $$"""
        {
          "mcpServers": {
            "mailvault": {
              "command": "{{(McpExePath ?? Path.Combine(AppContext.BaseDirectory, "mailvault.exe")).Replace("\\", "\\\\")}}",
              "args": ["mcp", "--workspace", "{{WorkspaceFolder.Replace("\\", "\\\\")}}"]
            }
          }
        }
        """;

    public SourceRulesViewModel(AppState state, IUiDialogs ui)
    {
        _state = state;
        _ui = ui;
        var s = state.Settings;
        SourceFolder = s.SourceFolder;
        WorkspaceFolder = s.WorkspaceFolder;
        Threshold = s.Threshold;
        foreach (var k in Enum.GetValues<McpClientKind>())
            McpClients.Add(new McpClientRow { Kind = k, Name = McpClientInstaller.DisplayName(k) });
        RefreshMcp();
        Discovery = new DomainDiscoveryViewModel(state, ui, LoadRules);
        RefreshSources();
        LoadRules();
        IsDirty = false;
        state.WorkspaceChanged += LoadRules;
        foreach (var c in new System.Collections.Specialized.INotifyCollectionChanged[] { InternalDomains, ClientDomains, ProjectRules, InternalTopics, Neutral })
            c.CollectionChanged += (_, _) => IsDirty = true;
        SelectedProjectParties.CollectionChanged += (_, _) =>
        {
            if (_syncingParties || SelectedProject is null) return;
            SelectedProject.Parties = [.. SelectedProjectParties];
            IsDirty = true;
        };
    }

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(Threshold) or nameof(SourceFolder))
            IsDirty = true;
    }

    partial void OnWorkspaceFolderChanged(string value)
    {
        OnPropertyChanged(nameof(McpConfigSnippet));
        RefreshMcp();
    }

    // ------------------------------------------------------------------ MCP clients
    /// <summary>mailvault.exe next to the app (installed), or the CLI build output when running from source.</summary>
    public static string? McpExePath { get; } = FindMcpExe();

    private static string? FindMcpExe()
    {
        var installed = Path.Combine(AppContext.BaseDirectory, "mailvault.exe");
        if (File.Exists(installed)) return installed;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var cli = Path.Combine(dir.FullName, "src", "MailVault.Cli", "bin");
            if (!Directory.Exists(cli)) continue;
            return Directory.GetFiles(cli, "mailvault.exe", SearchOption.AllDirectories)
                .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        }
        return null;
    }

    public bool HasMcpExe => McpExePath is not null;
    [ObservableProperty] public partial string McpStatus { get; set; } = "";

    private McpServerSpec? McpSpec => McpExePath is null ? null : McpServerSpec.ForWorkspace(McpExePath, WorkspaceFolder);

    [RelayCommand]
    private void RefreshMcp()
    {
        if (McpSpec is not { } spec) { McpStatus = Loc.T("Mcp.NoExe"); return; }
        foreach (var row in McpClients)
        {
            var st = _mcp.Inspect(row.Kind, spec);
            row.State = st.State;
            row.Detail = st.Detail;
            row.Files = string.Join("\n", st.Files.Select(f => $"{f.Path} — {Loc.T("Mcp.State." + f.State)}"));
        }
        McpStatus = Loc.F("Mcp.Command", McpExePath!, WorkspaceFolder);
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
        RefreshMcp();
        var errors = results.Where(r => r.Error is not null).ToList();
        if (errors.Count > 0)
        {
            _ui.Error(Loc.T("Mcp.Title"), string.Join("\n\n", errors.Select(r => $"{McpClientInstaller.DisplayName(r.Kind)}: {r.Error}")));
            return;
        }
        var changed = results.Where(r => r.Changed).Select(r => McpClientInstaller.DisplayName(r.Kind)).ToList();
        _ui.Info("", changed.Count == 0 ? Loc.T("Mcp.AlreadyUpToDate") : Loc.F("Mcp.Installed", string.Join(", ", changed)));
    }

    public IReadOnlyList<string> SelectedSources() => SourceFiles.Where(f => f.Include).Select(f => f.Path).ToList();

    [RelayCommand]
    private void BrowseSource()
    {
        if (_ui.PickFolder(Loc.T("Src.PickSource"), SourceFolder) is { } f) { SourceFolder = f; RefreshSources(); }
    }

    [RelayCommand]
    private void BrowseWorkspace()
    {
        if (_ui.PickFolder(Loc.T("Src.PickWorkspace"), WorkspaceFolder) is not { } f) return;
        try
        {
            _state.Settings.SourceFolder = SourceFolder;
            _state.Open(f);
            WorkspaceFolder = _state.Workspace.Root;
            _state.Settings.Save();
            _ui.Info("", Loc.F("Src.WorkspaceOpened", WorkspaceFolder));
        }
        catch (InvalidOperationException ex) { _ui.Error(Loc.T("Src.Workspace"), ex.Message); }
    }

    [RelayCommand]
    private void RefreshSources()
    {
        SourceFiles.Clear();
        if (Directory.Exists(SourceFolder))
        {
            var excluded = _state.Settings.ExcludedSources;
            foreach (var f in Directory.GetFiles(SourceFolder, "*.*")
                         .Where(p => p.EndsWith(".pst", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".ost", StringComparison.OrdinalIgnoreCase))
                         .Order())
            {
                var fi = new FileInfo(f);
                var item = new SourceFileItem
                {
                    Path = f, SizeText = $"{fi.Length / 1024d / 1024 / 1024:N1} GB",
                    Include = !excluded.Contains(fi.Name, StringComparer.OrdinalIgnoreCase),
                };
                item.PropertyChanged += (_, _) => { IsDirty = true; OnPropertyChanged(nameof(SelectedSourcesText)); };
                SourceFiles.Add(item);
            }
        }
        OnPropertyChanged(nameof(SelectedSourcesText));
    }

    [RelayCommand]
    private void SelectAllSources(string? value)
    {
        var on = value != "false";
        foreach (var f in SourceFiles) f.Include = on;
    }

    private void LoadRules()
    {
        var r = _state.Repo.LoadRules();
        Reset(InternalDomains, r.InternalDomains);
        Reset(ClientDomains, r.ClientDomains);
        Reset(ProjectRules, r.Projects);
        Reset(InternalTopics, r.InternalTopics);
        Reset(Neutral, r.Neutral);
        SelectedProject = null;
    }

    private static void Reset<T>(ObservableCollection<T> c, IEnumerable<T> items)
    {
        c.Clear();
        foreach (var i in items) c.Add(i);
    }

    private RuleSet CurrentRules() => new()
    {
        InternalDomains = [.. InternalDomains], ClientDomains = [.. ClientDomains], Projects = [.. ProjectRules],
        InternalTopics = [.. InternalTopics], Neutral = [.. Neutral],
    };

    [RelayCommand]
    private void SaveAll()
    {
        _state.Repo.SaveRules(CurrentRules());
        var s = _state.Settings;
        s.SourceFolder = SourceFolder;
        s.ExcludedSources = SourceFiles.Where(f => !f.Include).Select(f => f.Name).ToList();
        s.Threshold = Math.Clamp(Threshold, 1, 5);
        s.Save();
        var threshold = s.Threshold.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (_state.Repo.GetSetting("ai.threshold") != threshold)
        {
            _state.Repo.SetSetting("ai.threshold", threshold);
            _state.Repo.ApplyThreshold(s.Threshold);
        }
        IsDirty = false;
        _ui.Info("", Loc.T("Src.Saved"));
    }

    [RelayCommand]
    private void ExportRulesTemplate()
    {
        if (_ui.SaveFile(Loc.T("Rules.ExportTitle"), "Excel (*.xlsx)|*.xlsx", "MailVault_Rules.xlsx") is not { } path) return;
        RulesExcel.Export(CurrentRules(), path);
        _ui.Info("", Loc.F("Rules.Exported", path));
    }

    [RelayCommand]
    private void ImportRules()
    {
        if (_ui.OpenFile(Loc.T("Rules.ImportTitle"), "Excel (*.xlsx)|*.xlsx") is not { } path) return;
        try
        {
            var r = RulesExcel.Import(path);
            Reset(InternalDomains, r.InternalDomains);
            Reset(ClientDomains, r.ClientDomains);
            Reset(ProjectRules, r.Projects);
            Reset(InternalTopics, r.InternalTopics);
            Reset(Neutral, r.Neutral);
            IsDirty = true;
            _ui.Info("", Loc.F("Rules.Imported", r.ClientDomains.Count, r.Projects.Count, r.InternalTopics.Count));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
        {
            _ui.Error(Loc.T("Rules.ImportTitle"), ex.Message);
        }
    }

    [RelayCommand]
    private void CopyMcpConfig()
    {
        System.Windows.Clipboard.SetText(McpConfigSnippet);
        _ui.Info("", Loc.T("Ai.McpCopied"));
    }
}
