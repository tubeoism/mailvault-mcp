using System.ComponentModel;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailVault.Core.Classification;
using MailVault.Desktop.Services;

namespace MailVault.Desktop.ViewModels;

public sealed record TagOption(ParticipantTag Value, string Label);

public sealed partial class DiscoveredItemViewModel : ObservableObject
{
    public DiscoveredParticipant Data { get; }
    public ParticipantTag OriginalTag { get; }
    public string? OriginalName { get; }

    public DiscoveredItemViewModel(DiscoveredParticipant d)
    {
        Data = d;
        OriginalTag = d.CurrentTag;
        OriginalName = d.CurrentClientName;
        Tag = d.CurrentTag;
        ClientName = d.CurrentTag == ParticipantTag.ProjectParty ? null : d.CurrentClientName ?? ToTitle(d.SuggestedName);
        if (d.CurrentTag == ParticipantTag.ProjectParty) CurrentProjectLabel = d.CurrentClientName;
    }

    /// <summary>"Project (role)" when the key is already a party of a project.</summary>
    public string? CurrentProjectLabel { get; }
    public bool IsProjectParty => Tag == ParticipantTag.ProjectParty;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsChanged))] public partial string? Project { get; set; }
    [ObservableProperty] public partial string Role { get; set; } = Core.Domain.PartyRoles.Other;

    public string Key => Data.Key;
    public string Kind => Loc.T(Data.IsAddress ? "Disc.Kind.Address" : "Disc.Kind.Domain");
    public string Period => $"{Data.FirstSeenUtc:yyyy-MM} → {Data.LastSeenUtc:yyyy-MM}";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsChanged), nameof(IsProjectParty))] public partial ParticipantTag Tag { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsChanged))] public partial string? ClientName { get; set; }

    public bool IsChanged => Tag != OriginalTag
        || (Tag == ParticipantTag.Client && !string.Equals(ClientName, OriginalName, StringComparison.Ordinal))
        || (Tag == ParticipantTag.ProjectParty && Project is not null);

    /// <summary>Choosing "Khách hàng" without a name pre-fills the suggestion.</summary>
    partial void OnTagChanged(ParticipantTag value)
    {
        if (value == ParticipantTag.Client && string.IsNullOrWhiteSpace(ClientName)) ClientName = ToTitle(Data.SuggestedName) ?? Data.Key;
    }

    private static string? ToTitle(string? code) =>
        code is null ? null : code.Length <= 6 ? code : System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(code.ToLowerInvariant());
}

/// <summary>
/// Tab 1 › Phát hiện tên miền: lists every external domain (and individual Gmail/Yahoo… address) found after
/// extraction so the user can tag it as Internal / Client / Neutral in one place.
/// </summary>
public sealed partial class DomainDiscoveryViewModel : ObservableObject
{
    private readonly AppState _state;
    private readonly Action _rulesChanged;

    private IReadOnlyList<DiscoveredItemViewModel> _items = [];

    /// <summary>Replaced as a whole on each discovery: editing the source list under DeferRefresh made the bound
    /// DataGrid read the view while it was deferred and WPF threw.</summary>
    [ObservableProperty] public partial ICollectionView ItemsView { get; private set; }
    public IReadOnlyList<TagOption> TagOptions { get; } =
    [
        new(ParticipantTag.None, Loc.T("Disc.Tag.None")),
        new(ParticipantTag.Internal, Loc.T("Disc.Tag.Internal")),
        new(ParticipantTag.Client, Loc.T("Disc.Tag.Client")),
        new(ParticipantTag.Neutral, Loc.T("Disc.Tag.Neutral")),
        new(ParticipantTag.ProjectParty, Loc.T("Disc.Tag.ProjectParty")),
    ];

    /// <summary>Projects that can have parties (recurring and one-off).</summary>
    [ObservableProperty] public partial IReadOnlyList<string> ProjectNames { get; set; } = [];
    public IReadOnlyList<SourceRulesViewModel.RoleOption> RoleOptions => SourceRulesViewModel.PartyRoleOptions;

    [ObservableProperty] public partial bool OnlyUntagged { get; set; } = true;
    [ObservableProperty] public partial int MinEmails { get; set; } = 2;
    [ObservableProperty] public partial string Filter { get; set; } = "";
    [ObservableProperty] public partial string Status { get; set; } = Loc.T("Disc.StatusInitial");
    [ObservableProperty] public partial bool IsLoading { get; set; }
    [ObservableProperty] public partial bool HasItems { get; set; }

    private readonly IUiDialogs _ui;

    public DomainDiscoveryViewModel(AppState state, IUiDialogs ui, Action rulesChanged)
    {
        _state = state;
        _ui = ui;
        _rulesChanged = rulesChanged;
        ItemsView = MakeView(_items);
    }

    private ICollectionView MakeView(IReadOnlyList<DiscoveredItemViewModel> items) =>
        new ListCollectionView(items as System.Collections.IList ?? items.ToList()) { Filter = Matches };

    private bool Matches(object o) => o is DiscoveredItemViewModel i
            && (!OnlyUntagged || i.OriginalTag == ParticipantTag.None || i.IsChanged)
            && (Filter.Length == 0 || i.Key.Contains(Filter, StringComparison.OrdinalIgnoreCase)
                || i.Data.SampleSubjects.Contains(Filter, StringComparison.OrdinalIgnoreCase)
                || i.Data.DisplayNames.Contains(Filter, StringComparison.OrdinalIgnoreCase)
                || (i.ClientName?.Contains(Filter, StringComparison.OrdinalIgnoreCase) ?? false));

    partial void OnOnlyUntaggedChanged(bool value) => ItemsView.Refresh();
    partial void OnFilterChanged(string value) => ItemsView.Refresh();

    [RelayCommand]
    private async Task DiscoverAsync()
    {
        IsLoading = true;
        Status = Loc.T("Disc.Loading");
        var repo = _state.Repo;
        var rules = await UiTask.ReadAsync("Discovery.LoadRules", repo.LoadRules);
        ProjectNames = rules.Projects.Where(p => p.EffectiveKind != Core.Domain.ProjectKind.Internal)
            .Select(p => p.ProjectName).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCulture).ToList();
        var min = Math.Max(1, MinEmails);
        var list = await UiTask.ReadAsync("Discovery.Discover", () => DomainDiscovery.Discover(repo, rules, min));
        _items = list.Select(d => new DiscoveredItemViewModel(d)).ToList();
        ItemsView = MakeView(_items);
        HasItems = _items.Count > 0;
        IsLoading = false;
        var untagged = list.Count(d => d.CurrentTag == ParticipantTag.None);
        Status = Loc.F("Disc.Status", list.Count, min, untagged);
    }

    [RelayCommand]
    private async Task Apply()
    {
        var changed = _items.Where(i => i.IsChanged).ToList();
        var invalid = changed.Where(i => i.Tag == ParticipantTag.Client && string.IsNullOrWhiteSpace(i.ClientName)).ToList();
        if (invalid.Count > 0) { _ui.Error(Loc.T("Disc.Apply"), Loc.F("Disc.NeedClientName", string.Join(", ", invalid.Take(5).Select(i => i.Key)))); return; }
        var noProject = changed.Where(i => i.Tag == ParticipantTag.ProjectParty && string.IsNullOrWhiteSpace(i.Project)).ToList();
        if (noProject.Count > 0) { _ui.Error(Loc.T("Disc.Apply"), Loc.F("Disc.NeedProject", string.Join(", ", noProject.Take(5).Select(i => i.Key)))); return; }
        if (changed.Count == 0) { _ui.Info("", Loc.T("Disc.NoChanges")); return; }

        var repo = _state.Repo;
        var tags = changed.Select(i => (i.Key, i.Tag, i.ClientName, i.Project, i.Role)).ToList();
        if (!await UiTask.TryWriteAsync(_ui, Loc.T("Disc.Apply"), _state.Workspace, "Discovery.Apply", () =>
            {
                var rules = repo.LoadRules();
                foreach (var t in tags) DomainDiscovery.ApplyTag(rules, t.Key, t.Tag, t.ClientName, t.Project, t.Role);
                repo.SaveRules(rules);
            })) return;
        _rulesChanged();
        _ui.Info("", Loc.F("Disc.Applied", changed.Count));
        _ = DiscoverAsync();
    }

    /// <summary>Copies the suggested client code into the name column and tags the row as Client.</summary>
    [RelayCommand]
    private void AcceptSuggestions()
    {
        int n = 0;
        foreach (var i in ItemsView.Cast<DiscoveredItemViewModel>().Where(i => i.Tag == ParticipantTag.None && i.Data.SuggestedName is not null))
        {
            i.Tag = ParticipantTag.Client;
            n++;
        }
        _ui.Info("", Loc.F("Disc.SuggestionsAccepted", n));
    }
}
