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
    private readonly BackgroundLoader _page = new();
    private readonly BackgroundLoader _list = new();
    private readonly BackgroundLoader _profile = new();
    private IReadOnlyList<ProfileCandidate> _candidates = [];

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
    }

    partial void OnKindChanged(string value) => Load();
    /// <summary>Typing filters the loaded list in memory (no query per keystroke).</summary>
    partial void OnFilterChanged(string value) => ApplyFilter();

    [RelayCommand]
    public void Refresh() => UiTask.Forget(RefreshAsync());

    public async Task RefreshAsync()
    {
        var repo = _state.Repo;
        await _page.RunAsync("Profiles.Refresh",
            () => (new InsightService(repo).Progress(), new ServiceLineService(repo).List()),
            d =>
            {
                InsightProgress = Loc.F("Profiles.InsightProgress", d.Item1.Done, d.Item1.Eligible);
                ServiceLines.Clear();
                foreach (var s in d.Item2) ServiceLines.Add(s);
            });
        Load();
    }

    private void Load()
    {
        var (repo, kind) = (_state.Repo, Kind);
        _list.Start("Profiles.Candidates", () => new ProfileService(repo).Candidates(kind), c =>
        {
            _candidates = c;
            ApplyFilter();
        });
    }

    private void ApplyFilter()
    {
        var keep = Selected?.Name;
        var filter = Filter.Trim();
        Items.Clear();
        foreach (var c in _candidates.Where(c => filter.Length == 0 || c.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)))
            Items.Add(new ProfileItem { Candidate = c });
        Selected = Items.FirstOrDefault(i => i.Name == keep);
    }

    partial void OnSelectedChanged(ProfileItem? value)
    {
        if (value is null)
        {
            _profile.Invalidate();
            Profile = null;
            ProfileText = "";
            return;
        }
        var (repo, kind, name) = (_state.Repo, value.Candidate.Kind, value.Name);
        _profile.Start("Profiles.Get", () => new ProfileService(repo).Get(kind, name), p =>
        {
            Profile = p;
            ProfileText = p is null ? "" : ProfileService.ToMarkdown(p, "");
        });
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
    private async Task Export()
    {
        if (Selected is null || Profile is null) return;
        try
        {
            var (svc, kind, name, folder) = (new ProfileService(_state.Repo), Selected.Candidate.Kind, Selected.Name, Path.Combine(_state.Workspace.OutputRoot, "Profiles"));
            var path = await UiTask.ReadAsync("Profiles.Export", () => svc.Export(kind, name, folder));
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

    /// <summary>Saving a service line re-applies its keywords to every thread: done in the background.</summary>
    [RelayCommand]
    private async Task SaveLine()
    {
        try
        {
            var svc = new ServiceLineService(_state.Repo);
            var (name, keywords, folders) = (LineName, LineKeywords, SelectedLine?.Name == LineName.Trim() ? SelectedLine.FolderKeywords : null);
            if (!await UiTask.TryWriteAsync(_ui, Loc.T("Profiles.LinesTitle"), _state.Workspace, "Profiles.SaveLine",
                    () => svc.Upsert(name, keywords, folders, null))) return;
            LineName = LineKeywords = "";
            SelectedLine = null;
            await RefreshAsync();
        }
        catch (ArgumentException ex) { _ui.Error(Loc.T("Profiles.LinesTitle"), ex.Message); }
    }

    [RelayCommand]
    private async Task RemoveLine()
    {
        if (SelectedLine is not { } s) return;
        if (!_ui.Confirm(Loc.T("Profiles.LinesTitle"), Loc.F("Profiles.RemoveLineConfirm", s.Name, s.Threads))) return;
        var svc = new ServiceLineService(_state.Repo);
        if (!await UiTask.TryWriteAsync(_ui, Loc.T("Profiles.LinesTitle"), _state.Workspace, "Profiles.RemoveLine", () => svc.Remove(s.Name))) return;
        SelectedLine = null;
        LineName = LineKeywords = "";
        await RefreshAsync();
    }

    [RelayCommand]
    private async Task AddSuggested()
    {
        var svc = new ServiceLineService(_state.Repo);
        var existing = (await UiTask.ReadAsync("Profiles.LineNames", svc.Names)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var add = ServiceLineService.Suggested.Where(s => !existing.Contains(s.Name)).ToList();
        if (add.Count == 0) { _ui.Info("", Loc.T("Profiles.SuggestedNone")); return; }
        if (!_ui.Confirm(Loc.T("Profiles.LinesTitle"), Loc.F("Profiles.SuggestedConfirm", string.Join("\n", add.Select(a => $"• {a.Name}: {a.Keywords}"))))) return;
        if (!await UiTask.TryWriteAsync(_ui, Loc.T("Profiles.LinesTitle"), _state.Workspace, "Profiles.AddSuggested", () =>
            {
                foreach (var (name, keywords) in add) svc.Upsert(name, keywords, null, null);
            })) return;
        await RefreshAsync();
    }
}
