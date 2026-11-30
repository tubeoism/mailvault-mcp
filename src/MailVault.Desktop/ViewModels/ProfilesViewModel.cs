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
/// Profiles page: the knowledge built by the AI (insight pass + profiles) per client, project and service line, shown as
/// formatted text (citations open the email), exported as Markdown or PDF, and the request to paste into the AI assistant.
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
    /// <summary>Every name of the chosen kind, for the name drop-down.</summary>
    public ObservableCollection<string> Names { get; } = [];

    [ObservableProperty] public partial string Kind { get; set; } = "client";
    [ObservableProperty] public partial string Filter { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSelection))] public partial ProfileItem? Selected { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasProfile))] public partial Profile? Profile { get; set; }
    [ObservableProperty] public partial string ProfileText { get; set; } = "";
    [ObservableProperty] public partial string InsightProgress { get; set; } = "";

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
            () => new InsightService(repo).Progress(),
            d => InsightProgress = Loc.F("Profiles.InsightProgress", d.Done, d.Eligible));
        Load();
    }

    private void Load()
    {
        var (repo, kind) = (_state.Repo, Kind);
        _list.Start("Profiles.Candidates", () => new ProfileService(repo).Candidates(kind), c =>
        {
            _candidates = c;
            Names.Clear();
            foreach (var n in c.Select(x => x.Name).Order(StringComparer.CurrentCultureIgnoreCase)) Names.Add(n);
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
        // A name picked from the drop-down (or typed in full) opens that profile.
        Selected = Items.FirstOrDefault(i => string.Equals(i.Name, filter, StringComparison.OrdinalIgnoreCase))
                   ?? Items.FirstOrDefault(i => i.Name == keep);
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
        _profile.Start("Profiles.Get",
            () => (Profile: new ProfileService(repo).Get(kind, name), Firm: Core.Setup.WorkspaceSettings.Get(repo, Core.Setup.WorkspaceSettings.FirmName)),
            d =>
            {
                Profile = d.Profile;
                ProfileText = d.Profile is null ? "" : ProfileService.ToMarkdown(d.Profile, d.Firm);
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
    private Task Export() => ExportAs("md");

    /// <summary>The profile as a formatted A4 PDF (headings, lists, tables), opened when written.</summary>
    [RelayCommand]
    private Task ExportPdf() => ExportAs("pdf");

    /// <summary>A citation clicked in the profile: an email opens in the mail program (.eml), a thread citation is copied.</summary>
    [RelayCommand]
    private async Task OpenCitation(string? citation)
    {
        if (string.IsNullOrWhiteSpace(citation)) return;
        if (citation.StartsWith('E') && long.TryParse(citation[1..].Split('/')[0], out var emailId))
        {
            var ops = new Core.Agent.WorkspaceOperations(_state.Repo, _state.Workspace);
            try
            {
                var email = await UiTask.ReadAsync("Profiles.Citation", () => ops.GetEmail(emailId, 200));
                if (email.EmlPath is { } rel && email.EmlAvailable) { _ui.OpenPath(_state.Workspace.Resolve(rel)); return; }
            }
            catch (ArgumentException) { }
        }
        System.Windows.Clipboard.SetText(citation);
        _ui.Info("", Loc.F("Search.CitationCopied", citation));
    }

    private async Task ExportAs(string format)
    {
        if (Selected is null || Profile is null) return;
        try
        {
            var (svc, kind, name, folder) = (new ProfileService(_state.Repo), Selected.Candidate.Kind, Selected.Name, Path.Combine(_state.Workspace.OutputRoot, "Profiles"));
            var path = await UiTask.ReadAsync("Profiles.Export", () => svc.Export(kind, name, folder, format));
            _ui.OpenPath(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            _ui.Error(Loc.T("Profiles.Title"), ex.Message);
        }
    }
}
