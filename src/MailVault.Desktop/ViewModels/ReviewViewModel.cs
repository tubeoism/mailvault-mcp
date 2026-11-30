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
    private readonly Func<IReadOnlyList<(long EmailId, Disposition? Disposition)>, Task<bool>> _save;
    public EmailRecord Email { get; }
    public EmailAssessment? Assessment { get; }

    /// <param name="save">Stores overrides off the UI thread; false when the database stayed busy (nothing saved).</param>
    public EmailItemViewModel(EmailWithAssessment x, Func<IReadOnlyList<(long EmailId, Disposition? Disposition)>, Task<bool>> save)
    {
        _save = save;
        Email = x.Email;
        Assessment = x.Assessment;
        Disposition = x.Assessment?.EffectiveDisposition;
        IsOverridden = x.Assessment?.OverrideDisposition is not null;
    }

    /// <summary>Decided by one of the owner's retention rules (and not changed by hand).</summary>
    public bool IsByRule => !IsOverridden && Assessment?.RuleDisposition is not null;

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

    [ObservableProperty, NotifyPropertyChangedFor(nameof(DispositionText), nameof(IsByRule))] public partial bool IsOverridden { get; set; }

    public bool IsKeep => Disposition == Core.Domain.Disposition.Keep;
    public PackIconKind DispositionIcon => Disposition switch
    {
        Core.Domain.Disposition.Keep => PackIconKind.ArchiveCheckOutline,
        Core.Domain.Disposition.Delete => PackIconKind.DeleteOutline,
        _ => PackIconKind.ClockOutline,
    };
    public string DispositionText => Disposition switch
    {
        Core.Domain.Disposition.Keep => Loc.T(IsOverridden ? "Disp.KeepManual" : IsByRule ? "Disp.KeepRule" : "Disp.Keep"),
        Core.Domain.Disposition.Delete => Loc.T(IsOverridden ? "Disp.DeleteManual" : IsByRule ? "Disp.DeleteRule" : "Disp.Delete"),
        _ => Loc.T("Disp.Pending"),
    };

    public bool CanToggle => Assessment is not null;

    /// <summary>Kept by an open legal hold (never purged).</summary>
    [ObservableProperty] public partial bool IsHeld { get; set; }

    /// <summary>One-click KEEP ⇄ DELETE override; toggling back to the automatic decision (rule, else AI) clears the override.</summary>
    [RelayCommand]
    private async Task Toggle()
    {
        if (Assessment is null) return;
        var next = Disposition == Core.Domain.Disposition.Keep ? Core.Domain.Disposition.Delete : Core.Domain.Disposition.Keep;
        var change = OverrideFor(next);
        if (await _save([(Email.Id, change)])) Applied(next, change);
    }

    /// <summary>The override to store for <paramref name="next"/>: none when it equals the automatic decision (rule, else AI).</summary>
    public Disposition? OverrideFor(Disposition next) =>
        Assessment is not null && next == (Assessment.RuleDisposition ?? Assessment.AiDisposition) ? null : next;

    /// <summary>Shows a stored override.</summary>
    public void Applied(Disposition next, Disposition? stored)
    {
        if (Assessment is null) return;
        Assessment.OverrideDisposition = stored;
        IsOverridden = stored is not null;
        Disposition = next;
    }
}

/// <summary>One cited fact of a thread insight (decision, commitment, deadline, fee…).</summary>
public sealed record FactItem(Core.Knowledge.FactView Fact)
{
    public string KindText => Loc.T("Fact.Kind." + Fact.Kind);
    public string Text => Fact.Text;
    public string Meta => string.Join(" · ", new[] { Fact.Date, Fact.Actor }.Where(x => !string.IsNullOrWhiteSpace(x)));
    public string Citation => Fact.Citation;
    public long EmailId => Fact.EmailId;
}

/// <summary>Step 3 — 3-pane review workspace.</summary>
public sealed partial class ReviewViewModel : ObservableObject
{
    private readonly AppState _state;
    private readonly IUiDialogs _ui;

    private IReadOnlyList<ThreadListItem> _threads = [];
    private readonly BackgroundLoader _list = new();
    private readonly BackgroundLoader _detail = new();

    /// <summary>Grouped thread list; replaced as a whole on reload (adding 5000 items one by one regrouped each time).</summary>
    [ObservableProperty] public partial ICollectionView ThreadsView { get; private set; }
    public ObservableCollection<EmailItemViewModel> Emails { get; } = [];
    public ObservableCollection<string> Exchange { get; } = [];
    public IReadOnlyList<GroupFilterOption> GroupFilterOptions { get; } =
        [.. IngestViewModel.GroupFilterOptions, new(ThreadGroup.Unclassified, Loc.T("Group.Unclassified"))];

    [ObservableProperty] public partial string SearchText { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowClientFilter), nameof(ShowProjectFilter), nameof(ShowTopicFilter))]
    public partial GroupFilterOption SelectedGroupFilter { get; set; } = IngestViewModel.GroupFilterOptions[0];

    /// <summary>Clients, projects and internal topics to show (several each; "not labelled yet" included).</summary>
    public MultiSelectFilter ClientFilter { get; } = new("Search.Clients");
    public MultiSelectFilter ProjectFilter { get; } = new("Search.Projects");
    public MultiSelectFilter TopicFilter { get; } = new("Review.Topics");
    public bool ShowClientFilter => SelectedGroupFilter?.Value is null or ThreadGroup.Client or ThreadGroup.Project;
    public bool ShowProjectFilter => SelectedGroupFilter?.Value is null or ThreadGroup.Client or ThreadGroup.Project;
    public bool ShowTopicFilter => SelectedGroupFilter?.Value is null or ThreadGroup.Internal;

    // ------------------------------------------------------------------ legal hold
    public ObservableCollection<Core.Evidence.HoldInfo> OpenHolds { get; } = [];
    [ObservableProperty] public partial Core.Evidence.HoldInfo? HoldForAdd { get; set; }
    /// <summary>Open holds covering the selected thread or some of its emails ("" = none).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsHeld))] public partial string HeldBy { get; set; } = "";
    public bool IsHeld => HeldBy.Length > 0;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSelection))] public partial ThreadListItem? SelectedThread { get; set; }
    [ObservableProperty] public partial EmailItemViewModel? SelectedEmail { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsAnalysed), nameof(NeedsUpdate), nameof(IsManual), nameof(ClientProject))] public partial ThreadRecord? Detail { get; set; }
    [ObservableProperty] public partial string ListStatus { get; set; } = "";

    public bool HasSelection => SelectedThread is not null;

    // ------------------------------------------------------------------ insight (second AI pass)
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasInsight), nameof(InsightTopics))] public partial Core.Knowledge.InsightView? Insight { get; set; }
    public ObservableCollection<FactItem> Facts { get; } = [];
    public bool HasInsight => Insight is not null;
    public string InsightTopics => Insight is null ? "" : string.Join(" · ", Insight.Topics.Concat(Insight.ServiceLines));

    /// <summary>Selects the email a fact cites.</summary>
    [RelayCommand]
    private void OpenFact(FactItem? fact)
    {
        if (fact is not null && Emails.FirstOrDefault(e => e.Email.Id == fact.EmailId) is { } email) SelectedEmail = email;
    }

    /// <summary>Puts the thread in another group by hand; rules never change a manual group afterwards.</summary>
    [RelayCommand]
    private async Task ChangeGroup()
    {
        if (Detail is null) return;
        var repo = _state.Repo;
        var rules = await UiTask.ReadAsync("Review.LoadRules", repo.LoadRules);
        var dialog = new Views.ManualGroupWindow(Detail,
            rules.ClientDomains.Select(c => c.ClientName),
            rules.Projects.Select(p => p.ProjectName),
            rules.InternalTopics.Select(t => t.Topic))
        {
            Owner = System.Windows.Application.Current?.MainWindow,
        };
        if (dialog.ShowDialog() != true) return;
        var id = Detail.Id;
        try
        {
            var (group, name, note) = (dialog.Group, dialog.EntityName, dialog.Note);
            if (!await UiTask.TryWriteAsync(_ui, Loc.T("ManualGroup.Title"), _state.Workspace, "Review.ChangeGroup", () =>
                    repo.SetThreadClassification([id], group,
                        group == Core.Domain.ThreadGroup.Client ? name : null,
                        group == Core.Domain.ThreadGroup.Project ? name : null,
                        group == Core.Domain.ThreadGroup.Internal ? name : null, note))) return;
        }
        catch (ArgumentException ex)
        {
            _ui.Error(Loc.T("ManualGroup.Title"), ex.Message);
            return;
        }
        await ReloadAsync();
        SelectedThread = _threads.FirstOrDefault(t => t.Id == id);
        _ui.Info("", Loc.T("ManualGroup.Done"));
    }
    public bool IsManual => Detail?.IsManuallyClassified == true;
    public string? ClientProject => Detail is { Group: Core.Domain.ThreadGroup.Client, ProjectName: { Length: > 0 } p } ? p : null;

    /// <summary>Removes the manual classification of the selected thread and applies the rules to it at once.</summary>
    [RelayCommand]
    private async Task ClearManual()
    {
        if (Detail is null) return;
        var id = Detail.Id;
        var repo = _state.Repo;
        if (!await UiTask.TryWriteAsync(_ui, Loc.T("ManualGroup.Title"), _state.Workspace, "Review.ClearManual", () =>
            {
                repo.ClearThreadClassification([id]);
                Core.Ingestion.IngestionPipeline.ClassifyThreads(repo, [id], null, CancellationToken.None);
            })) return;
        await ReloadAsync();
        SelectedThread = _threads.FirstOrDefault(t => t.Id == id);
    }
    public bool IsAnalysed => Detail?.ProblemContext is not null;
    /// <summary>Analysed before, then new emails joined the thread: they are not scored yet.</summary>
    public bool NeedsUpdate => Detail?.AnalysisStatus == AnalysisStatus.NeedsUpdate
                               || (Detail?.ProblemContext is not null && Detail.AnalysisStatus is AnalysisStatus.Pending or AnalysisStatus.Failed);

    public ReviewViewModel(AppState state, IUiDialogs ui)
    {
        _state = state;
        _ui = ui;
        ThreadsView = MakeView(_threads);
        state.WorkspaceChanged += Reload;
        ClientFilter.Committed += Reload;
        ProjectFilter.Committed += Reload;
        TopicFilter.Committed += Reload;
    }

    /// <summary>Nested groups render as two header levels (group, then client/project/topic).</summary>
    private static ICollectionView MakeView(IReadOnlyList<ThreadListItem> items)
    {
        var view = new ListCollectionView(items as System.Collections.IList ?? items.ToList());
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ThreadListItem.Group)));
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ThreadListItem.EntityName)));
        return view;
    }

    partial void OnSelectedGroupFilterChanged(GroupFilterOption value) => Reload();

    [RelayCommand]
    public void Reload() => _list.Start("Review.Reload", LoadList(), ApplyList);

    public Task ReloadAsync() => _list.RunAsync("Review.Reload", LoadList(), ApplyList);

    private sealed record ListData(IReadOnlyList<ThreadListItem> Items, ThreadLabels Labels, IReadOnlyList<Core.Evidence.HoldInfo> Holds);

    private Func<ListData> LoadList()
    {
        var group = SelectedGroupFilter?.Value;
        // Hidden drop-downs do not filter (e.g. topics while looking at clients).
        var q = new ThreadQuery(SearchText, group,
            ShowClientFilter ? ClientFilter.SelectedValues : null, ShowClientFilter && ClientFilter.UnlabeledSelected,
            ShowProjectFilter ? ProjectFilter.SelectedValues : null, ShowProjectFilter && ProjectFilter.UnlabeledSelected,
            ShowTopicFilter ? TopicFilter.SelectedValues : null, ShowTopicFilter && TopicFilter.UnlabeledSelected);
        var repo = _state.Repo;
        return () => new ListData(repo.QueryThreads(q), repo.ListThreadLabels(), new Core.Evidence.HoldService(repo).List(includeReleased: false));
    }

    private void ApplyList(ListData d)
    {
        _threads = d.Items;
        ThreadsView = MakeView(d.Items);
        ListStatus = d.Items.Count >= Repository.ReviewListLimit
            ? Loc.F("Review.Truncated", Repository.ReviewListLimit)
            : Loc.F("Review.ThreadCount", d.Items.Count);
        ClientFilter.Load(d.Labels.Clients);
        ProjectFilter.Load(d.Labels.Projects);
        TopicFilter.Load(d.Labels.Topics);
        var keep = HoldForAdd?.Id;
        OpenHolds.Clear();
        foreach (var h in d.Holds) OpenHolds.Add(h);
        HoldForAdd = OpenHolds.FirstOrDefault(h => h.Id == keep) ?? OpenHolds.FirstOrDefault();
    }

    // ------------------------------------------------------------------ legal hold
    /// <summary>Preserves the whole selected thread under the chosen hold (scope per setting holds.thread_scope).</summary>
    [RelayCommand]
    private Task HoldThread() => SelectedThread is { } t ? Hold(null, t.Id, t.Subject) : Task.CompletedTask;

    /// <summary>Preserves one email under the chosen hold.</summary>
    [RelayCommand]
    private Task HoldEmail(EmailItemViewModel? email) =>
        email is null ? Task.CompletedTask : Hold(email.Email.Id, null, $"E{email.Email.Id}");

    private async Task Hold(long? emailId, long? threadId, string what)
    {
        if (HoldForAdd is not { } hold) { _ui.Info("", Loc.T("Review.NoHold")); return; }
        var svc = new Core.Evidence.HoldService(_state.Repo);
        Core.Evidence.HoldChange? r = null;
        try
        {
            if (!await UiTask.TryWriteAsync(_ui, Loc.T("Nav.Review"), _state.Workspace, "Review.Hold", () =>
                    r = emailId is { } e ? svc.Add(hold.Id, [e], null, null) : svc.Add(hold.Id, null, [threadId!.Value], null))) return;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { _ui.Error(Loc.T("Nav.Review"), ex.Message); return; }
        _ui.Info("", r!.EmailsAdded + r.ThreadsAdded == 0 ? Loc.F("Search.AlreadyHeld", hold.Name) : Loc.F("Review.Held", what, hold.Name, r.EmailsAdded));
        if (SelectedThread is { } sel) RefreshHolds(sel.Id);
    }

    /// <summary>Creates a hold from the review page (name, matter, reason) and selects it.</summary>
    [RelayCommand]
    private async Task NewHold()
    {
        var dialog = new Views.NewHoldWindow { Owner = System.Windows.Application.Current?.MainWindow };
        if (dialog.ShowDialog() != true) return;
        var svc = new Core.Evidence.HoldService(_state.Repo);
        Core.Evidence.HoldInfo? created = null;
        try
        {
            var (name, matter, reason) = (dialog.HoldName, dialog.Matter, dialog.Reason);
            if (!await UiTask.TryWriteAsync(_ui, Loc.T("Nav.Review"), _state.Workspace, "Review.NewHold", () => created = svc.Create(name, matter, reason))) return;
        }
        catch (ArgumentException ex) { _ui.Error(Loc.T("Nav.Review"), ex.Message); return; }
        OpenHolds.Insert(0, created!);
        HoldForAdd = created;
    }

    private readonly BackgroundLoader _holds = new();

    private void RefreshHolds(long threadId)
    {
        var repo = _state.Repo;
        _holds.Start("Review.Holds", () =>
        {
            var svc = new Core.Evidence.HoldService(repo);
            return (Names: svc.OpenHoldsFor(threadId), Emails: svc.HeldEmailsOfThread(threadId));
        }, d =>
        {
            if (SelectedThread?.Id != threadId) return;
            HeldBy = string.Join(", ", d.Names);
            foreach (var e in Emails) e.IsHeld = d.Emails.Contains(e.Email.Id);
        });
    }

    private sealed record ThreadDetail(ThreadRecord? Thread, IReadOnlyList<EmailWithAssessment> Emails, Core.Knowledge.InsightView? Insight);

    partial void OnSelectedThreadChanged(ThreadListItem? value)
    {
        Emails.Clear();
        Exchange.Clear();
        Facts.Clear();
        Insight = null;
        Detail = null;
        SelectedEmail = null;
        HeldBy = "";
        if (value is null) { _detail.Invalidate(); return; }
        RefreshHolds(value.Id);
        var (repo, id) = (_state.Repo, value.Id);
        _detail.Start("Review.ThreadDetail",
            () => new ThreadDetail(repo.GetThread(id), repo.GetThreadEmailsWithAssessments(id), new Core.Knowledge.InsightService(repo).Get(id)),
            ApplyDetail);
    }

    private void ApplyDetail(ThreadDetail d)
    {
        Detail = d.Thread;
        foreach (var b in AnalysisValidator.ParseExchange(Detail?.ProfessionalExchangeJson)) Exchange.Add(b);
        foreach (var e in d.Emails) Emails.Add(new EmailItemViewModel(e, SaveOverridesAsync));
        Insight = d.Insight;
        foreach (var f in Insight?.Facts ?? []) Facts.Add(new FactItem(f));
        SelectedEmail = Emails.FirstOrDefault();
        if (Detail is { } t) RefreshHolds(t.Id);
    }

    private Task<bool> SaveOverridesAsync(IReadOnlyList<(long EmailId, Disposition? Disposition)> changes)
    {
        var repo = _state.Repo;
        return UiTask.TryWriteAsync(_ui, Loc.T("Nav.Review"), _state.Workspace, "Review.SetOverride", () => repo.SetOverrides(changes));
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
    private Task KeepAll() => SetAll(Disposition.Keep);

    [RelayCommand]
    private Task DeleteAll() => SetAll(Disposition.Delete);

    /// <summary>Every email of the thread at once, in one transaction.</summary>
    private async Task SetAll(Disposition d)
    {
        var items = Emails.Where(e => e.CanToggle && e.Disposition != d).Select(e => (Item: e, Stored: e.OverrideFor(d))).ToList();
        if (items.Count == 0) return;
        if (!await SaveOverridesAsync(items.Select(x => (x.Item.Email.Id, x.Stored)).ToList())) return;
        foreach (var (item, stored) in items) item.Applied(d, stored);
        _ui.Info("", Loc.F(d == Disposition.Keep ? "Review.KeptAll" : "Review.DeletedAll", items.Count));
    }
}
