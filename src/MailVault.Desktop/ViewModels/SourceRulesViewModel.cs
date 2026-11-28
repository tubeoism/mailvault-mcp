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

/// <summary>Step 1 — data sources, workspace, AI provider and classification rules.</summary>
public sealed partial class SourceRulesViewModel : ObservableObject
{
    private readonly AppState _state;
    private readonly IUiDialogs _ui;
    private readonly AssistantViewModel _assistant;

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

    [ObservableProperty] public partial string SourceFolder { get; set; }
    [ObservableProperty] public partial string WorkspaceFolder { get; set; }
    [ObservableProperty] public partial int Threshold { get; set; }
    [ObservableProperty] public partial bool IsDirty { get; set; }

    public string SelectedSourcesText => Loc.F("Src.SelectedCount", SourceFiles.Count(f => f.Include), SourceFiles.Count);

    public SourceRulesViewModel(AppState state, IUiDialogs ui, AssistantViewModel assistant)
    {
        _state = state;
        _ui = ui;
        _assistant = assistant;
        var s = state.Settings;
        SourceFolder = s.SourceFolder;
        WorkspaceFolder = s.WorkspaceFolder;
        Threshold = CurrentThreshold();
        Discovery = new DomainDiscoveryViewModel(state, ui, LoadRules);
        RefreshSources();
        LoadRules();
        IsDirty = false;
        state.WorkspaceChanged += () =>
        {
            LoadRules();
            WorkspaceFolder = _state.Workspace.Root;
            Threshold = CurrentThreshold();
            IsDirty = false;
        };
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

    /// <summary>The KEEP threshold stored in the workspace (default 3).</summary>
    private int CurrentThreshold() =>
        int.TryParse(_state.Repo.GetSetting("ai.threshold"), out var t) && t is >= 1 and <= 5 ? t : 3;

    public IReadOnlyList<string> SelectedSources() => SourceFiles.Where(f => f.Include).Select(f => f.Path).ToList();

    [RelayCommand]
    private void BrowseSource()
    {
        if (_ui.PickFolder(Loc.T("Src.PickSource"), SourceFolder) is { } f) { SourceFolder = f; RefreshSources(); }
    }

    /// <summary>
    /// Switch to another workspace folder: move or copy the data there (verified copy), or just open it. The MCP entries
    /// of the AI tools are then pointed at the new folder.
    /// </summary>
    [RelayCommand]
    private void BrowseWorkspace()
    {
        if (_ui.PickFolder(Loc.T("Src.PickWorkspace"), WorkspaceFolder) is not { } f) return;
        _state.Settings.SourceFolder = SourceFolder;
        var dialog = new Views.WorkspaceMoveWindow(_state.Workspace, f, _state.ProtectedSourceFolders)
        {
            Owner = System.Windows.Application.Current?.MainWindow,
        };
        dialog.ShowDialog();
        if (!dialog.Completed) return;
        try
        {
            _state.Open(f);
            WorkspaceFolder = _state.Workspace.Root;
            _state.Settings.Save();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            _ui.Error(Loc.T("Src.Workspace"), ex.Message);
            return;
        }
        var updated = _assistant.UpdateInstalledEntries();
        var message = dialog.Mode switch
        {
            Core.WorkspaceMoveMode.Move when dialog.Result?.OldFolderKept == true => Loc.F("Move.DoneOldKept", WorkspaceFolder),
            Core.WorkspaceMoveMode.Move => Loc.F("Move.DoneMoved", WorkspaceFolder),
            Core.WorkspaceMoveMode.Copy => Loc.F("Move.DoneCopied", WorkspaceFolder),
            _ => Loc.F("Src.WorkspaceOpened", WorkspaceFolder),
        };
        if (updated.Count > 0) message += " " + Loc.F("Move.McpUpdated", string.Join(", ", updated));
        _ui.Info("", message);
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
        s.Save();
        var value = Math.Clamp(Threshold, 1, 5);
        var threshold = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (_state.Repo.GetSetting("ai.threshold") != threshold)
        {
            _state.Repo.SetSetting("ai.threshold", threshold);
            _state.Repo.ApplyThreshold(value);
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

}
