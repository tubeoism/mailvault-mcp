using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailVault.Core.Analysis;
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

public sealed record ProviderOption(AiProvider Value, string Label, string Description);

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

    public IReadOnlyList<ProviderOption> Providers { get; } =
    [
        new(AiProvider.Claude, "Claude (Anthropic API)", Loc.T("Ai.Provider.Claude")),
        new(AiProvider.ClaudeTeamsMcp, "Claude for Teams (MCP)", Loc.T("Ai.Provider.Mcp")),
        new(AiProvider.OpenAICompatible, "OpenAI-compatible", Loc.T("Ai.Provider.OpenAI")),
        new(AiProvider.Ollama, "Ollama (local)", Loc.T("Ai.Provider.Ollama")),
    ];

    [ObservableProperty] public partial string SourceFolder { get; set; }
    [ObservableProperty] public partial string WorkspaceFolder { get; set; }
    [ObservableProperty] public partial AiProvider Provider { get; set; }
    [ObservableProperty] public partial string Model { get; set; }
    [ObservableProperty] public partial string? Endpoint { get; set; }
    [ObservableProperty] public partial string ApiKeyInput { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StoredKeyText))] public partial bool HasStoredKey { get; set; }
    [ObservableProperty] public partial int Threshold { get; set; }
    [ObservableProperty] public partial int MaxParallel { get; set; }
    [ObservableProperty] public partial decimal InputPrice { get; set; }
    [ObservableProperty] public partial decimal OutputPrice { get; set; }
    [ObservableProperty] public partial bool IsDirty { get; set; }

    public string StoredKeyText => Loc.T(HasStoredKey ? "Ai.KeyStored" : "Ai.KeyMissing");
    public string SelectedSourcesText => Loc.F("Src.SelectedCount", SourceFiles.Count(f => f.Include), SourceFiles.Count);

    public bool IsMcpMode => Provider == AiProvider.ClaudeTeamsMcp;
    public bool NeedsEndpoint => Provider is AiProvider.OpenAICompatible or AiProvider.Ollama;
    public bool NeedsApiKey => Provider is AiProvider.Claude or AiProvider.OpenAICompatible;
    public bool ShowsPricing => Provider is AiProvider.Claude or AiProvider.OpenAICompatible;

    public string McpConfigSnippet =>
        $$"""
        {
          "mcpServers": {
            "mailvault": {
              "command": "{{Path.Combine(AppContext.BaseDirectory, "mailvault.exe").Replace("\\", "\\\\")}}",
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
        Provider = s.Provider;
        Model = s.Model;
        Endpoint = s.Endpoint;
        Threshold = s.Threshold;
        MaxParallel = s.MaxParallel;
        InputPrice = s.InputPricePerMTok;
        OutputPrice = s.OutputPricePerMTok;
        HasStoredKey = s.GetApiKey(s.Provider) is not null;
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
        if (e.PropertyName is nameof(Provider) or nameof(Model) or nameof(Endpoint) or nameof(ApiKeyInput) or nameof(Threshold)
            or nameof(MaxParallel) or nameof(InputPrice) or nameof(OutputPrice) or nameof(SourceFolder))
            IsDirty = true;
    }

    partial void OnProviderChanged(AiProvider value)
    {
        Model = AiProviderSettings.DefaultModel(value);
        HasStoredKey = _state.Settings.GetApiKey(value) is not null;
        OnPropertyChanged(nameof(IsMcpMode));
        OnPropertyChanged(nameof(NeedsEndpoint));
        OnPropertyChanged(nameof(NeedsApiKey));
        OnPropertyChanged(nameof(ShowsPricing));
    }

    partial void OnModelChanged(string value)
    {
        var (i, o) = AiProviderSettings.DefaultPrice(Provider, value);
        if (i > 0 || Provider is AiProvider.Ollama or AiProvider.ClaudeTeamsMcp) { InputPrice = i; OutputPrice = o; }
    }

    partial void OnWorkspaceFolderChanged(string value) => OnPropertyChanged(nameof(McpConfigSnippet));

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
        s.Provider = Provider;
        s.Model = Model;
        s.Endpoint = Endpoint;
        s.Threshold = Math.Clamp(Threshold, 1, 5);
        s.MaxParallel = Math.Clamp(MaxParallel, 1, 16);
        s.InputPricePerMTok = InputPrice;
        s.OutputPricePerMTok = OutputPrice;
        if (!string.IsNullOrWhiteSpace(ApiKeyInput)) { s.SetApiKey(Provider, ApiKeyInput); ApiKeyInput = ""; }
        HasStoredKey = s.GetApiKey(Provider) is not null;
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
    private void ClearApiKey()
    {
        _state.Settings.SetApiKey(Provider, null);
        _state.Settings.Save();
        HasStoredKey = false;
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
