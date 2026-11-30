using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailVault.Core.Knowledge;
using MailVault.Desktop.Services;

namespace MailVault.Desktop.ViewModels;

/// <summary>
/// Settings → Service lines: the firm's practice areas (tax, audit, M&amp;A…) with the keywords and Outlook folder words
/// that put a thread in each, plus a note. Saving re-applies the rule to every thread (background).
/// </summary>
public sealed partial class ServiceLinesViewModel : ObservableObject
{
    private readonly AppState _state;
    private readonly IUiDialogs _ui;
    private readonly BackgroundLoader _loader = new();

    public ObservableCollection<ServiceLine> Lines { get; } = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsEditing))] public partial ServiceLine? Selected { get; set; }
    [ObservableProperty] public partial string Name { get; set; } = "";
    [ObservableProperty] public partial string Keywords { get; set; } = "";
    [ObservableProperty] public partial string FolderKeywords { get; set; } = "";
    [ObservableProperty] public partial string Note { get; set; } = "";
    [ObservableProperty] public partial string Summary { get; set; } = "";

    /// <summary>An existing line is selected (Remove is available).</summary>
    public bool IsEditing => Selected is not null;

    public ServiceLinesViewModel(AppState state, IUiDialogs ui)
    {
        _state = state;
        _ui = ui;
        state.WorkspaceChanged += Refresh;
    }

    public void Refresh() => UiTask.Forget(RefreshAsync());

    public Task RefreshAsync()
    {
        var repo = _state.Repo;
        return _loader.RunAsync("ServiceLines.Refresh", () => new ServiceLineService(repo).List(), list =>
        {
            var keep = Selected?.Name;
            Lines.Clear();
            foreach (var s in list) Lines.Add(s);
            Selected = Lines.FirstOrDefault(l => l.Name == keep);
            Summary = Loc.F("Lines.Summary", list.Count, list.Sum(l => l.Threads));
        });
    }

    partial void OnSelectedChanged(ServiceLine? value)
    {
        if (value is null) return;
        Name = value.Name;
        Keywords = value.Keywords;
        FolderKeywords = value.FolderKeywords;
        Note = value.Note ?? "";
    }

    /// <summary>Clears the form for a new service line.</summary>
    [RelayCommand]
    private void New()
    {
        Selected = null;
        Name = Keywords = FolderKeywords = Note = "";
    }

    /// <summary>Saving re-applies the keywords to every thread: done in the background.</summary>
    [RelayCommand]
    private async Task Save()
    {
        var svc = new ServiceLineService(_state.Repo);
        // A new name saves a new service line (the old one stays until removed, with its manual and AI memberships).
        var (name, keywords, folders, note) = (Name.Trim(), Keywords, FolderKeywords, Note);
        try
        {
            if (!await UiTask.TryWriteAsync(_ui, Loc.T("Profiles.LinesTitle"), _state.Workspace, "ServiceLines.Save",
                    () => svc.Upsert(name, keywords, folders, note))) return;
        }
        catch (ArgumentException ex) { _ui.Error(Loc.T("Profiles.LinesTitle"), ex.Message); return; }
        _ui.Info("", Loc.F("Lines.Saved", name));
        await RefreshAsync();
        Selected = Lines.FirstOrDefault(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    [RelayCommand]
    private async Task Remove()
    {
        if (Selected is not { } s) return;
        if (!_ui.Confirm(Loc.T("Profiles.LinesTitle"), Loc.F("Profiles.RemoveLineConfirm", s.Name, s.Threads))) return;
        var svc = new ServiceLineService(_state.Repo);
        if (!await UiTask.TryWriteAsync(_ui, Loc.T("Profiles.LinesTitle"), _state.Workspace, "ServiceLines.Remove", () => svc.Remove(s.Name))) return;
        New();
        await RefreshAsync();
    }

    [RelayCommand]
    private async Task AddSuggested()
    {
        var svc = new ServiceLineService(_state.Repo);
        var existing = (await UiTask.ReadAsync("ServiceLines.Names", svc.Names)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var add = ServiceLineService.Suggested.Where(s => !existing.Contains(s.Name)).ToList();
        if (add.Count == 0) { _ui.Info("", Loc.T("Profiles.SuggestedNone")); return; }
        if (!_ui.Confirm(Loc.T("Profiles.LinesTitle"), Loc.F("Profiles.SuggestedConfirm", string.Join("\n", add.Select(a => $"• {a.Name}: {a.Keywords}"))))) return;
        if (!await UiTask.TryWriteAsync(_ui, Loc.T("Profiles.LinesTitle"), _state.Workspace, "ServiceLines.AddSuggested", () =>
            {
                foreach (var (name, keywords) in add) svc.Upsert(name, keywords, null, null);
            })) return;
        await RefreshAsync();
    }
}
