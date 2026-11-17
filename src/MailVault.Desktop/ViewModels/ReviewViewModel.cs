using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MaterialDesignThemes.Wpf;
using MailVault.Core.Analysis;
using MailVault.Core.Data;
using MailVault.Core.Domain;
using MailVault.Desktop.Services;

namespace MailVault.Desktop.ViewModels;

public sealed partial class EmailItemViewModel : ObservableObject
{
    private readonly Repository _repo;
    public EmailRecord Email { get; }
    public EmailAssessment? Assessment { get; }

    public EmailItemViewModel(Repository repo, EmailWithAssessment x)
    {
        _repo = repo;
        Email = x.Email;
        Assessment = x.Assessment;
        Disposition = x.Assessment?.EffectiveDisposition;
        IsOverridden = x.Assessment?.OverrideDisposition is not null;
    }

    public string Sender => Email.SenderName ?? Email.SenderAddress ?? "?";
    public string SentText => Email.SentUtc?.ToLocalTime().ToString("g") ?? "";
    public string Score => Assessment?.RetentionScore.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "–";
    public int ScoreValue => Assessment?.RetentionScore ?? 0;
    public string Rationale => Assessment?.Rationale ?? Loc.T("Review.NotAnalysed");
    public IReadOnlyList<string> Attachments =>
        Email.AttachmentNames.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    public bool HasAttachments => Email.AttachmentCount > 0;
    /// <summary>The AI skipped this email; it was kept by default and should be reviewed by hand.</summary>
    public bool IsDefaultKeep => Assessment?.IsDefaultKeep == true;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(DispositionText), nameof(IsKeep), nameof(DispositionIcon))]
    public partial Disposition? Disposition { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(DispositionText))] public partial bool IsOverridden { get; set; }

    public bool IsKeep => Disposition == Core.Domain.Disposition.Keep;
    public PackIconKind DispositionIcon => Disposition switch
    {
        Core.Domain.Disposition.Keep => PackIconKind.ArchiveCheckOutline,
        Core.Domain.Disposition.Delete => PackIconKind.DeleteOutline,
        _ => PackIconKind.ClockOutline,
    };
    public string DispositionText => Disposition switch
    {
        Core.Domain.Disposition.Keep => Loc.T(IsOverridden ? "Disp.KeepManual" : "Disp.Keep"),
        Core.Domain.Disposition.Delete => Loc.T(IsOverridden ? "Disp.DeleteManual" : "Disp.Delete"),
        _ => Loc.T("Disp.Pending"),
    };

    public bool CanToggle => Assessment is not null;

    /// <summary>One-click KEEP ⇄ DELETE override; toggling back to the AI decision clears the override.</summary>
    [RelayCommand]
    private void Toggle()
    {
        if (Assessment is null) return;
        var next = Disposition == Core.Domain.Disposition.Keep ? Core.Domain.Disposition.Delete : Core.Domain.Disposition.Keep;
        Disposition? stored = next == Assessment.AiDisposition ? null : next;
        _repo.SetOverride(Email.Id, stored);
        Assessment.OverrideDisposition = stored;
        IsOverridden = stored is not null;
        Disposition = next;
    }
}

/// <summary>Step 3 — 3-pane review workspace.</summary>
public sealed partial class ReviewViewModel : ObservableObject
{
    private readonly AppState _state;
    private readonly IUiDialogs _ui;

    public ObservableCollection<ThreadListItem> Threads { get; } = [];
    public ICollectionView ThreadsView { get; }
    public ObservableCollection<EmailItemViewModel> Emails { get; } = [];
    public ObservableCollection<string> Exchange { get; } = [];
    public IReadOnlyList<GroupFilterOption> GroupFilterOptions => IngestViewModel.GroupFilterOptions;

    [ObservableProperty] public partial string SearchText { get; set; } = "";
    [ObservableProperty] public partial GroupFilterOption SelectedGroupFilter { get; set; } = IngestViewModel.GroupFilterOptions[0];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSelection))] public partial ThreadListItem? SelectedThread { get; set; }
    [ObservableProperty] public partial EmailItemViewModel? SelectedEmail { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsAnalysed), nameof(NeedsUpdate), nameof(IsManual), nameof(ClientProject))] public partial ThreadRecord? Detail { get; set; }
    [ObservableProperty] public partial string ListStatus { get; set; } = "";

    public bool HasSelection => SelectedThread is not null;
    public bool IsManual => Detail?.IsManuallyClassified == true;
    public string? ClientProject => Detail is { Group: Core.Domain.ThreadGroup.Client, ProjectName: { Length: > 0 } p } ? p : null;

    /// <summary>Removes the manual classification of the selected thread and applies the rules to it at once.</summary>
    [RelayCommand]
    private void ClearManual()
    {
        if (Detail is null) return;
        _state.Repo.ClearThreadClassification([Detail.Id]);
        Core.Ingestion.IngestionPipeline.ClassifyThreads(_state.Repo, [Detail.Id], null, CancellationToken.None);
        var id = Detail.Id;
        Reload();
        SelectedThread = Threads.FirstOrDefault(t => t.Id == id);
    }
    public bool IsAnalysed => Detail?.ProblemContext is not null;
    /// <summary>Analysed before, then new emails joined the thread: they are not scored yet.</summary>
    public bool NeedsUpdate => Detail?.AnalysisStatus == AnalysisStatus.NeedsUpdate
                               || (Detail?.ProblemContext is not null && Detail.AnalysisStatus is AnalysisStatus.Pending or AnalysisStatus.Failed);

    public ReviewViewModel(AppState state, IUiDialogs ui)
    {
        _state = state;
        _ui = ui;
        ThreadsView = CollectionViewSource.GetDefaultView(Threads);
        ThreadsView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ThreadListItem.Group)));
        ThreadsView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ThreadListItem.EntityName)));
        // Nested groups render as two header levels (group, then client/project/topic).
        state.WorkspaceChanged += Reload;
    }

    partial void OnSelectedGroupFilterChanged(GroupFilterOption value) => Reload();

    [RelayCommand]
    public void Reload()
    {
        var items = _state.Repo.QueryThreads(SearchText, SelectedGroupFilter?.Value);
        Threads.Clear();
        foreach (var t in items) Threads.Add(t);
        ListStatus = items.Count >= 5000 ? Loc.T("Review.Truncated") : Loc.F("Review.ThreadCount", items.Count);
    }

    partial void OnSelectedThreadChanged(ThreadListItem? value)
    {
        Emails.Clear();
        Exchange.Clear();
        Detail = null;
        SelectedEmail = null;
        if (value is null) return;
        Detail = _state.Repo.GetThread(value.Id);
        foreach (var b in AnalysisValidator.ParseExchange(Detail?.ProfessionalExchangeJson)) Exchange.Add(b);
        foreach (var e in _state.Repo.GetThreadEmailsWithAssessments(value.Id)) Emails.Add(new EmailItemViewModel(_state.Repo, e));
        SelectedEmail = Emails.FirstOrDefault();
    }

    [RelayCommand]
    private void OpenEml()
    {
        if (SelectedEmail?.Email.EmlPath is not { } rel) return;
        var full = _state.Workspace.Resolve(rel);
        if (System.IO.File.Exists(full)) _ui.OpenPath(full);
        else _ui.Error(Loc.T("Review.OpenEml"), Loc.F("Review.EmlMissing", full));
    }

    [RelayCommand]
    private void KeepAll() => SetAll(Disposition.Keep);

    [RelayCommand]
    private void DeleteAll() => SetAll(Disposition.Delete);

    private void SetAll(Disposition d)
    {
        var changed = 0;
        foreach (var e in Emails.Where(e => e.CanToggle && e.Disposition != d)) { e.ToggleCommand.Execute(null); changed++; }
        if (changed > 0) _ui.Info("", Loc.F(d == Disposition.Keep ? "Review.KeptAll" : "Review.DeletedAll", changed));
    }
}
