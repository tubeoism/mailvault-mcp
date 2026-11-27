using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailVault.Core.Knowledge;
using MailVault.Desktop.Services;

namespace MailVault.Desktop.ViewModels;

/// <summary>One client / project / service line in the profiles list.</summary>
public sealed class ProfileItem
{
    public required ProfileCandidate Candidate { get; init; }
    public string Name => Candidate.Name;
    public string Meta => Loc.F("Profiles.Meta", Candidate.Threads, Candidate.WithInsight, Candidate.Last);
    public string StatusText => Loc.T("Profiles.Status." + Candidate.Status);
    public bool IsCurrent => Candidate.Status == ProfileStatus.Current;
}

/// <summary>
/// Profiles page: the knowledge built by the AI (insight pass + profiles) per client, project and service line, the
/// service-line taxonomy, and the request to paste into the AI assistant to create or update a profile.
/// </summary>
public sealed partial class ProfilesViewModel : ObservableObject
{
    private readonly AppState _state;
    private readonly IUiDialogs _ui;

    public sealed record Option(string Value, string Label);

    public IReadOnlyList<Option> Kinds { get; } =
        [new("client", Loc.T("Profiles.Kind.client")), new("project", Loc.T("Profiles.Kind.project")), new("service_line", Loc.T("Profiles.Kind.service_line"))];

    public ObservableCollection<ProfileItem> Items { get; } = [];
    public ObservableCollection<ServiceLine> ServiceLines { get; } = [];

    [ObservableProperty] public partial string Kind { get; set; } = "client";
    [ObservableProperty] public partial string Filter { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSelection))] public partial ProfileItem? Selected { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasProfile))] public partial Profile? Profile { get; set; }
    [ObservableProperty] public partial string ProfileText { get; set; } = "";
    [ObservableProperty] public partial string InsightProgress { get; set; } = "";

    [ObservableProperty] public partial ServiceLine? SelectedLine { get; set; }
    [ObservableProperty] public partial string LineName { get; set; } = "";
    [ObservableProperty] public partial string LineKeywords { get; set; } = "";

    public bool HasSelection => Selected is not null;
    public bool HasProfile => Profile is not null;

    public ProfilesViewModel(AppState state, IUiDialogs ui)
    {
        _state = state;
        _ui = ui;
        state.WorkspaceChanged += Refresh;
        Refresh();
    }

    partial void OnKindChanged(string value) => Load();
    partial void OnFilterChanged(string value) => Load();

    [RelayCommand]
    public void Refresh()
    {
        var p = new InsightService(_state.Repo).Progress();
        InsightProgress = Loc.F("Profiles.InsightProgress", p.Done, p.Eligible);
        ServiceLines.Clear();
        foreach (var s in new ServiceLineService(_state.Repo).List()) ServiceLines.Add(s);
        Load();
    }

    private void Load()
    {
        var keep = Selected?.Name;
        Items.Clear();
        foreach (var c in new ProfileService(_state.Repo).Candidates(Kind)
                     .Where(c => string.IsNullOrWhiteSpace(Filter) || c.Name.Contains(Filter.Trim(), StringComparison.OrdinalIgnoreCase)))
            Items.Add(new ProfileItem { Candidate = c });
        Selected = Items.FirstOrDefault(i => i.Name == keep);
    }

    partial void OnSelectedChanged(ProfileItem? value)
    {
        Profile = value is null ? null : new ProfileService(_state.Repo).Get(value.Candidate.Kind, value.Name);
        ProfileText = Profile is null ? "" : ProfileService.ToMarkdown(Profile, "");
    }

    [RelayCommand]
    private void CopyRequest()
    {
        if (Selected is null) return;
        var text = Loc.F(Profile is null ? "Profiles.RequestNew" : "Profiles.RequestUpdate", Loc.T("Profiles.Kind." + Selected.Candidate.Kind).ToLowerInvariant(), Selected.Name);
        System.Windows.Clipboard.SetText(text);
        _ui.Info("", Loc.T("Profiles.RequestCopied"));
    }

    [RelayCommand]
    private void Export()
    {
        if (Selected is null || Profile is null) return;
        try
        {
            var path = new ProfileService(_state.Repo).Export(Selected.Candidate.Kind, Selected.Name, Path.Combine(_state.Workspace.OutputRoot, "Profiles"));
            _ui.OpenPath(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            _ui.Error(Loc.T("Profiles.Title"), ex.Message);
        }
    }

    // ------------------------------------------------------------------ service lines
    partial void OnSelectedLineChanged(ServiceLine? value)
    {
        if (value is null) return;
        LineName = value.Name;
        LineKeywords = value.Keywords;
    }

    [RelayCommand]
    private void SaveLine()
    {
        try
        {
            new ServiceLineService(_state.Repo).Upsert(LineName, LineKeywords, SelectedLine?.Name == LineName.Trim() ? SelectedLine.FolderKeywords : null, null);
            LineName = LineKeywords = "";
            SelectedLine = null;
            Refresh();
        }
        catch (ArgumentException ex) { _ui.Error(Loc.T("Profiles.LinesTitle"), ex.Message); }
    }

    [RelayCommand]
    private void RemoveLine()
    {
        if (SelectedLine is not { } s) return;
        if (!_ui.Confirm(Loc.T("Profiles.LinesTitle"), Loc.F("Profiles.RemoveLineConfirm", s.Name, s.Threads))) return;
        new ServiceLineService(_state.Repo).Remove(s.Name);
        SelectedLine = null;
        LineName = LineKeywords = "";
        Refresh();
    }

    [RelayCommand]
    private void AddSuggested()
    {
        var existing = new ServiceLineService(_state.Repo).Names().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var add = ServiceLineService.Suggested.Where(s => !existing.Contains(s.Name)).ToList();
        if (add.Count == 0) { _ui.Info("", Loc.T("Profiles.SuggestedNone")); return; }
        if (!_ui.Confirm(Loc.T("Profiles.LinesTitle"), Loc.F("Profiles.SuggestedConfirm", string.Join("\n", add.Select(a => $"• {a.Name}: {a.Keywords}"))))) return;
        var svc = new ServiceLineService(_state.Repo);
        foreach (var (name, keywords) in add) svc.Upsert(name, keywords, null, null);
        Refresh();
    }
}
