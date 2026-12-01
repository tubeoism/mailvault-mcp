using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailVault.Core.Agent;
using MailVault.Core.Domain;
using MailVault.Core.Export;
using MailVault.Desktop.Services;

namespace MailVault.Desktop.ViewModels;

/// <summary>Step 2 — the grouping rules.</summary>
public sealed partial class SourceRulesViewModel : ObservableObject
{
    private readonly AppState _state;
    private readonly IUiDialogs _ui;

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

    [ObservableProperty] public partial bool IsDirty { get; set; }

    public SourceRulesViewModel(AppState state, IUiDialogs ui)
    {
        _state = state;
        _ui = ui;
        Discovery = new DomainDiscoveryViewModel(state, ui, LoadRules);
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

    private readonly BackgroundLoader _loader = new();

    /// <summary>Loads the rules when the page is shown, unless there are unsaved edits on it.</summary>
    public void Refresh()
    {
        if (!IsDirty) LoadRules();
    }

    /// <summary>Reads the rules in the background and shows them (not dirty afterwards).</summary>
    private void LoadRules()
    {
        var repo = _state.Repo;
        _loader.Start("Rules.Load", repo.LoadRules, r =>
        {
            Reset(InternalDomains, r.InternalDomains);
            Reset(ClientDomains, r.ClientDomains);
            Reset(ProjectRules, r.Projects);
            Reset(InternalTopics, r.InternalTopics);
            Reset(Neutral, r.Neutral);
            SelectedProject = null;
            IsDirty = false;
        });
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
    private async Task SaveAll()
    {
        var (repo, rules) = (_state.Repo, CurrentRules());
        if (!await UiTask.TryWriteAsync(_ui, Loc.T("Nav.Rules"), _state.Workspace, "Rules.Save", () => repo.SaveRules(rules))) return;
        IsDirty = false;
        _ui.Info("", Loc.T("Src.Saved"));
    }

    [RelayCommand]
    private void ExportRules()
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
            if (!_ui.Confirm(Loc.T("Rules.ImportTitle"), Loc.F("Rules.ImportConfirm",
                    r.InternalDomains.Count, r.ClientDomains.Count, r.Projects.Count, r.InternalTopics.Count, r.Neutral.Count))) return;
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
