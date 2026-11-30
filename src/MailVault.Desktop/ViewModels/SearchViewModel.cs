using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailVault.Core;
using MailVault.Core.Agent;
using MailVault.Core.Domain;
using MailVault.Core.Search;
using MailVault.Desktop.Services;

namespace MailVault.Desktop.ViewModels;

/// <summary>One search result (an email or a thread).</summary>
public sealed class SearchResultItem
{
    public required string Title { get; init; }
    public required string Meta { get; init; }
    public required string Snippet { get; init; }
    public required string Citation { get; init; }
    public long? EmailId { get; init; }
    /// <summary>Set for an attachment hit: the attachment of <see cref="EmailId"/> whose text matched.</summary>
    public int? AttachmentOrdinal { get; init; }
    public long? ThreadId { get; init; }
    public string? Badge { get; init; }
}

/// <summary>An email of the thread shown in the detail pane.</summary>
public sealed record ThreadEmailItem(long Id, string Header, string Body, string? Decision);

/// <summary>
/// Search page: ranked full-text search over the archive (the same index the AI uses through the <c>search</c> tool),
/// with filters, highlighted snippets and a reader for the selected email or thread.
/// </summary>
public sealed partial class SearchViewModel : ObservableObject
{
    private readonly AppState _state;
    private readonly IUiDialogs _ui;
    private int _offset;
    private const int PageSize = 50;
    private readonly BackgroundLoader _status = new();
    // A new search interrupts the one it replaces (Enter pressed again while a slow search runs).
    private readonly BackgroundLoader _page = new(cancelPrevious: true);
    private readonly BackgroundLoader _detail = new();
    private string _threadInsight = "";

    public sealed record Option(string Value, string Label);

    public IReadOnlyList<Option> Groups { get; } =
    [
        new("", Loc.T("Search.AllGroups")), new("CLIENT", Loc.T("Group.Client")), new("PROJECT", Loc.T("Group.Project")),
        new("INTERNAL", Loc.T("Group.Internal")), new("UNCLASSIFIED", Loc.T("Group.Unclassified")),
    ];

    /// <summary>Clients to search in (several; "not labelled yet" included).</summary>
    public MultiSelectFilter ClientFilter { get; } = new("Search.Clients");
    /// <summary>Projects to search in (several; "not labelled yet" included).</summary>
    public MultiSelectFilter ProjectFilter { get; } = new("Search.Projects");
    private bool _searched;

    public IReadOnlyList<Option> Sorts { get; } =
        [new("relevance", Loc.T("Search.SortRelevance")), new("newest", Loc.T("Search.SortNewest")), new("oldest", Loc.T("Search.SortOldest"))];

    public ObservableCollection<SearchResultItem> Results { get; } = [];
    public ObservableCollection<ThreadEmailItem> ThreadEmails { get; } = [];
    public ObservableCollection<Core.Evidence.HoldInfo> OpenHolds { get; } = [];
    [ObservableProperty] public partial Core.Evidence.HoldInfo? HoldForAdd { get; set; }

    [ObservableProperty] public partial string Query { get; set; } = "";
    /// <summary>0 = emails, 1 = threads, 2 = attachments.</summary>
    [ObservableProperty] public partial int Scope { get; set; }
    [ObservableProperty] public partial string AttachmentHeader { get; set; } = "";
    [ObservableProperty] public partial string? AttachmentBody { get; set; }
    [ObservableProperty] public partial int AttachmentsPending { get; set; }
    [ObservableProperty] public partial bool UseMeaning { get; set; } = true;
    [ObservableProperty] public partial bool SemanticReady { get; set; }
    [ObservableProperty] public partial string SemanticText { get; set; } = "";
    [ObservableProperty] public partial int SemanticPending { get; set; }
    public bool CanEmbed => SemanticReady && SemanticPending > 0;
    public bool NeedsModel => !SemanticReady;
    public bool AttachmentsMissing => AttachmentsPending > 0;
    public string AttachmentsPendingText => Loc.F("Search.AttachmentsPending", AttachmentsPending);
    public string ReaderBody => AttachmentBody ?? Email?.Body ?? "";
    public bool HasAttachmentHeader => AttachmentHeader.Length > 0;
    [ObservableProperty] public partial string GroupFilter { get; set; } = "";
    [ObservableProperty] public partial string Sender { get; set; } = "";
    [ObservableProperty] public partial string Recipient { get; set; } = "";
    [ObservableProperty] public partial DateTime? From { get; set; }
    [ObservableProperty] public partial DateTime? To { get; set; }
    [ObservableProperty] public partial bool IncludeCold { get; set; }
    [ObservableProperty] public partial string Sort { get; set; } = "relevance";

    [ObservableProperty] public partial string Summary { get; set; } = "";
    [ObservableProperty] public partial bool CanLoadMore { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IndexMissing))] public partial bool IndexComplete { get; set; } = true;
    [ObservableProperty] public partial bool IsBusy { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSelection))] public partial SearchResultItem? Selected { get; set; }
    [ObservableProperty] public partial EmailDetail? Email { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ThreadGroupText))] public partial ThreadView? Thread { get; set; }

    public bool IndexMissing => !IndexComplete;
    public bool HasSelection => Selected is not null;
    public bool ShowEmail => Email is not null;
    public bool ShowThread => Thread is not null;
    public string ThreadSummary => Thread?.ProblemContext ?? "";

    /// <summary>Insight of the thread in the reader (issue → approach → outcome), when the AI has made one.</summary>
    public string ThreadInsight => Thread is null ? "" : _threadInsight;

    private static string InsightText(Core.Knowledge.InsightView? i)
    {
        if (i is null) return "";
        var parts = new[] { (Loc.T("Insight.Issue"), i.Issue), (Loc.T("Insight.Approach"), i.Approach), (Loc.T("Insight.Outcome"), i.Outcome) };
        return string.Join("\n", parts.Where(p => !string.IsNullOrWhiteSpace(p.Item2)).Select(p => $"{p.Item1}: {p.Item2}"));
    }
    public string EmailSources => Email is null ? "" : string.Join("\n", Email.Sources.Select(s => $"{s.Pst} › {s.Folder}"));

    public SearchViewModel(AppState state, IUiDialogs ui)
    {
        _state = state;
        _ui = ui;
        state.WorkspaceChanged += () => { Results.Clear(); Clear(); Refresh(); };
        ClientFilter.Committed += RerunIfSearched;
        ProjectFilter.Committed += RerunIfSearched;
    }

    private void RerunIfSearched()
    {
        if (_searched) Run();
    }

    private WorkspaceOperations Ops => new(_state.Repo, _state.Workspace);

    private sealed record StatusData(bool IndexComplete, int AttachmentsPending, Core.Semantic.SemanticProgress Semantic, bool ModelDirSet,
        IReadOnlyList<Core.Evidence.HoldInfo> Holds, Core.Data.ThreadLabels Labels);

    /// <summary>Index, attachment and meaning-search status plus open holds, loaded in the background.</summary>
    public void Refresh() => _status.Start("Search.Refresh", LoadStatus(), ApplyStatus);

    public Task RefreshAsync() => _status.RunAsync("Search.Refresh", LoadStatus(), ApplyStatus);

    private Func<StatusData> LoadStatus()
    {
        var (repo, ws) = (_state.Repo, _state.Workspace);
        return () => new StatusData(
            new SearchService(repo).IndexComplete,
            new Core.Attachments.AttachmentService(repo, ws).Progress().Pending,
            // Status checks the model files without loading the model (seconds): opening Search or Settings stays quick;
            // the model loads on the first search by meaning.
            Core.Semantic.SemanticService.Status(repo),
            !string.IsNullOrEmpty(Core.Setup.WorkspaceSettings.Get(repo, Core.Setup.WorkspaceSettings.SemanticModelDir)),
            new Core.Evidence.HoldService(repo).List(includeReleased: false),
            repo.ListThreadLabels());
    }

    private void ApplyStatus(StatusData d)
    {
        IndexComplete = d.IndexComplete;
        AttachmentsPending = d.AttachmentsPending;
        var sp = d.Semantic;
        SemanticReady = sp.ModelReady;
        SemanticPending = sp.Pending;
        SemanticText = !sp.ModelReady
            ? (sp.Problem is { } pr && d.ModelDirSet ? pr : Loc.T("Search.SemanticOff"))
            : Loc.F("Search.SemanticOn", sp.Embedded, sp.Eligible, sp.Model)
              + (sp.Skipped > 0 ? " " + Loc.F("Search.SemanticSkipped", sp.Skipped, sp.TotalThreads) : "");
        OnPropertyChanged(nameof(CanEmbed));
        OnPropertyChanged(nameof(NeedsModel));
        OnPropertyChanged(nameof(AttachmentsMissing));
        OnPropertyChanged(nameof(AttachmentsPendingText));
        var keep = HoldForAdd?.Id;
        OpenHolds.Clear();
        foreach (var h in d.Holds) OpenHolds.Add(h);
        HoldForAdd = OpenHolds.FirstOrDefault(h => h.Id == keep) ?? OpenHolds.FirstOrDefault();
        ClientFilter.Load(d.Labels.Clients);
        ProjectFilter.Load(d.Labels.Projects);
    }

    /// <summary>Preserves the selected email, or the whole selected thread, under the chosen legal hold.</summary>
    [RelayCommand]
    private async Task AddToHold()
    {
        if (Selected is null) return;
        if (HoldForAdd is not { } hold) { _ui.Info("", Loc.T("Search.NoHold")); return; }
        try
        {
            var svc = new Core.Evidence.HoldService(_state.Repo);
            var (emailId, threadId) = (Email?.Id, Selected.ThreadId);
            var r = await UiTask.WriteAsync("Search.AddToHold", () => emailId is { } eid
                ? svc.Add(hold.Id, [eid], null, null)
                : svc.Add(hold.Id, null, [threadId!.Value], null));
            _ui.Info("", r.EmailsAdded + r.ThreadsAdded == 0 ? Loc.F("Search.AlreadyHeld", hold.Name) : Loc.F("Search.Held", Selected.Citation, hold.Name));
        }
        catch (Exception ex) when (Core.Data.SqliteBusy.IsBusy(ex)) { UiTask.ShowBusy(_ui, Loc.T("Search.Title"), _state.Workspace, ex); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { _ui.Error(Loc.T("Search.Title"), ex.Message); }
    }

    [RelayCommand]
    private void Run()
    {
        _offset = 0;
        Results.Clear();
        Clear();
        LoadPage();
    }

    [RelayCommand]
    private void LoadMore() => LoadPage();

    private sealed record PageData(int Total, bool IndexComplete, Action AddItems);

    private void LoadPage()
    {
        var filters = Filters();
        if (string.IsNullOrWhiteSpace(Query) && !filters.Narrows) { Summary = Loc.T("Search.TypeSomething"); return; }
        _searched = true;
        var (repo, query, scope, meaning, offset, sortName) = (_state.Repo, Query, Scope, UseMeaning && SemanticReady, _offset, Sort);
        _page.Start("Search.Run", () =>
        {
            try { return QueryPage(repo, query, scope, meaning, offset, filters, sortName); }
            catch (ArgumentException ex) { return ex.Message; }
        }, result =>
        {
            if (result is not PageData page) { Summary = (string)result; return; }
            page.AddItems();
            IndexComplete = page.IndexComplete;
            _offset = Results.Count;
            CanLoadMore = _offset < page.Total;
            Summary = page.Total == 0 ? Loc.T("Search.NoResults") : Loc.F("Search.Count", page.Total, Results.Count);
        });
    }

    /// <summary>Runs the search (background thread); the returned action adds the result rows on the UI thread.</summary>
    /// <summary>The filters set on the page (UI thread).</summary>
    private SearchFilters Filters() => new(
        GroupFilter switch
        {
            "CLIENT" => ThreadGroup.Client, "PROJECT" => ThreadGroup.Project, "INTERNAL" => ThreadGroup.Internal,
            "UNCLASSIFIED" => ThreadGroup.Unclassified, _ => null,
        },
        From: From?.Date is { } f ? DateTime.SpecifyKind(f, DateTimeKind.Utc) : null,
        To: To?.Date is { } t ? DateTime.SpecifyKind(t, DateTimeKind.Utc) : null,
        Sender: Blank(Sender), Recipient: Blank(Recipient), IncludeCold: IncludeCold,
        Clients: ClientFilter.SelectedValues, ClientUnlabeled: ClientFilter.UnlabeledSelected,
        Projects: ProjectFilter.SelectedValues, ProjectUnlabeled: ProjectFilter.UnlabeledSelected);

    private static string? Blank(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private object QueryPage(Core.Data.Repository repo, string query, int scope, bool meaning, int offset,
        SearchFilters filters, string sortName)
    {
        {
            var svc = new SearchService(repo);
            var sort = sortName switch { "newest" => SearchSort.Newest, "oldest" => SearchSort.Oldest, _ => SearchSort.Relevance };
            // No words: list what the filters select (newest first unless "oldest"); attachments need words.
            if (string.IsNullOrWhiteSpace(query))
            {
                if (scope == 2) return Loc.T("Search.AttachmentsNeedWords");
                var browseSort = sort == SearchSort.Oldest ? SearchSort.Oldest : SearchSort.Newest;
                if (scope == 1)
                {
                    var tp = svc.BrowseThreads(filters, browseSort, PageSize, offset);
                    return new PageData(tp.Total, tp.IndexComplete, () => AddThreads(tp.Items));
                }
                var ep = svc.BrowseEmails(filters, browseSort, PageSize, offset);
                return new PageData(ep.Total, ep.IndexComplete, () => AddEmails(ep.Items));
            }
            if (scope == 2)
            {
                var page = svc.SearchAttachments(query, filters, sort, PageSize, offset);
                return new PageData(page.Total, page.IndexComplete, () =>
                {
                foreach (var h in page.Items)
                    Results.Add(new SearchResultItem
                    {
                        Title = h.FileName, Citation = h.Citation, EmailId = h.EmailId, ThreadId = h.ThreadId, AttachmentOrdinal = h.Ordinal,
                        Snippet = h.Snippet, Meta = $"{h.Subject} · {h.From} · {h.Sent:d}",
                    });
                });
            }
            if (scope == 1 && meaning)
            {
                var page = Core.Semantic.SemanticService.ForWorkspace(repo).SearchThreads(query, filters, keyword: true, semantic: true, PageSize, offset);
                return new PageData(page.Total, page.IndexComplete, () =>
                {
                foreach (var x in page.Items)
                {
                    var h = x.Thread;
                    Results.Add(new SearchResultItem
                    {
                        Title = h.Subject, Citation = h.Citation, ThreadId = h.ThreadId, Snippet = h.Snippet,
                        Meta = $"{Entity(h.Group, h.Client, h.Project, h.Topic)} · {h.First:d} – {h.Last:d} · {Loc.F("Search.EmailCount", h.Emails)}",
                        Badge = x.KeywordRank is null ? Loc.T("Search.ByMeaning") : h.Analysed ? Loc.T("Search.AiBadge") : null,
                    });
                }
                });
            }
            if (scope == 1)
            {
                var page = svc.SearchThreads(query, filters, sort, PageSize, offset);
                return new PageData(page.Total, page.IndexComplete, () => AddThreads(page.Items));
            }
            {
                var page = svc.SearchEmails(query, filters, sort, PageSize, offset);
                return new PageData(page.Total, page.IndexComplete, () => AddEmails(page.Items));
            }
        }
    }

    private void AddThreads(IEnumerable<ThreadSearchHit> hits)
    {
        foreach (var h in hits)
            Results.Add(new SearchResultItem
            {
                Title = h.Subject, Citation = h.Citation, ThreadId = h.ThreadId, Snippet = h.Snippet,
                Meta = $"{Entity(h.Group, h.Client, h.Project, h.Topic)} · {h.First:d} – {h.Last:d} · {Loc.F("Search.EmailCount", h.Emails)}",
                Badge = h.Analysed ? Loc.T("Search.AiBadge") : null,
            });
    }

    private void AddEmails(IEnumerable<EmailSearchHit> hits)
    {
        foreach (var h in hits)
            Results.Add(new SearchResultItem
            {
                Title = h.Subject, Citation = h.Citation, EmailId = h.EmailId, ThreadId = h.ThreadId, Snippet = h.Snippet,
                Meta = $"{h.From} · {h.Sent:g} · {Entity(h.Group, h.Client, h.Project, h.Topic)}",
                Badge = h.Disposition is null ? null : h.Disposition == "KEEP" ? Loc.T("Search.Keep") : Loc.T("Search.Delete"),
            });
    }

    /// <summary>Group of the thread in the reader, in the interface language.</summary>
    public string ThreadGroupText => Thread is null ? "" : Loc.T("Group." + Thread.Thread.Group switch
    {
        "CLIENT" => "Client", "PROJECT" => "Project", "INTERNAL" => "Internal", _ => "Unclassified",
    });

    private static string Entity(string group, string? client, string? project, string? topic) =>
        Loc.T("Group." + group switch { "CLIENT" => "Client", "PROJECT" => "Project", "INTERNAL" => "Internal", _ => "Unclassified" }) +
        (project is not null ? " › " + project : client is not null ? " › " + client : topic is not null ? " › " + topic : "");

    private sealed record DetailData(EmailDetail? Email, Core.Attachments.AttachmentText? Attachment, ThreadView? Thread,
        Core.Knowledge.InsightView? Insight, string? Error);

    partial void OnSelectedChanged(SearchResultItem? value)
    {
        Clear();
        if (value is null) { _detail.Invalidate(); return; }
        var ops = Ops;
        var repo = _state.Repo;
        _detail.Start("Search.Detail", () =>
        {
            try
            {
                if (value.EmailId is { } id)
                    return new DetailData(ops.GetEmail(id, 100_000),
                        value.AttachmentOrdinal is { } ord ? ops.Attachments.GetText(id, ord, 200_000) : null, null, null, null);
                if (value.ThreadId is { } tid)
                    return new DetailData(null, null, ops.GetThread(tid, 0, 100, 20_000), new Core.Knowledge.InsightService(repo).Get(tid), null);
                return new DetailData(null, null, null, null, null);
            }
            catch (ArgumentException ex) { return new DetailData(null, null, null, null, ex.Message); }
        }, d =>
        {
            if (d.Error is not null) _ui.Error(Loc.T("Search.Title"), d.Error);
            Email = d.Email;
            if (d.Attachment is { } a)
            {
                AttachmentHeader = Loc.F("Search.AttachmentHeader", a.FileName, a.Status);
                AttachmentBody = a.Text;
            }
            _threadInsight = InsightText(d.Insight);
            Thread = d.Thread;
            foreach (var e in d.Thread?.Emails ?? []) ThreadEmailItems(e);
            NotifyDetail();
        });
    }

    private void ThreadEmailItems(EmailView e) =>
        ThreadEmails.Add(new ThreadEmailItem(e.Id, $"{e.From} · {e.Sent:g}", e.Body,
            e.Disposition is null ? null : Loc.F("Search.DispScore", Loc.T(e.Disposition == "KEEP" ? "Disp.Keep" : e.Disposition == "DELETE" ? "Disp.Delete" : "Disp.Pending"), e.Score)));

    private void Clear()
    {
        Email = null;
        Thread = null;
        AttachmentHeader = "";
        AttachmentBody = null;
        ThreadEmails.Clear();
        NotifyDetail();
    }

    private void NotifyDetail()
    {
        OnPropertyChanged(nameof(ShowEmail));
        OnPropertyChanged(nameof(ReaderBody));
        OnPropertyChanged(nameof(HasAttachmentHeader));
        OnPropertyChanged(nameof(ShowThread));
        OnPropertyChanged(nameof(ThreadSummary));
        OnPropertyChanged(nameof(ThreadInsight));
        OnPropertyChanged(nameof(EmailSources));
    }

    [RelayCommand]
    private void OpenThreadOfEmail()
    {
        if (Email?.ThreadId is not { } tid) return;
        var item = new SearchResultItem { Title = Email.ThreadSubject ?? Email.Subject, Meta = "", Snippet = "", Citation = $"T{tid}", ThreadId = tid };
        Selected = item;
    }

    [RelayCommand]
    private void OpenEml()
    {
        if (Email?.EmlPath is not { } rel || !Email.EmlAvailable) { _ui.Info("", Loc.T("Search.NoEml")); return; }
        Process.Start(new ProcessStartInfo(_state.Workspace.Resolve(rel)) { UseShellExecute = true });
    }

    [RelayCommand]
    private void CopyCitation()
    {
        if (Selected is null) return;
        System.Windows.Clipboard.SetText(Selected.Citation);
        _ui.Info("", Loc.F("Search.CitationCopied", Selected.Citation));
    }

    /// <summary>Points the workspace at a local embedding model folder (validated) for search by meaning.</summary>
    [RelayCommand]
    private async Task PickModel()
    {
        var folder = _ui.PickFolder(Loc.T("Search.PickModel"), Path.Combine(_state.Workspace.Root, "models"));
        if (folder is null) return;
        try
        {
            var value = Core.Setup.WorkspaceSettings.Normalize(Core.Setup.WorkspaceSettings.Find(Core.Setup.WorkspaceSettings.SemanticModelDir), folder);
            var repo = _state.Repo;
            if (!await UiTask.TryWriteAsync(_ui, Loc.T("Search.Title"), _state.Workspace, "Search.PickModel", () =>
                {
                    repo.SetSetting(Core.Setup.WorkspaceSettings.SemanticModelDir, value);
                    repo.RecordAudit("settings.update", "setting", Core.Setup.WorkspaceSettings.SemanticModelDir, value);
                })) return;
        }
        catch (ArgumentException ex) { _ui.Error(Loc.T("Search.Title"), ex.Message); }
        await RefreshAsync();
        if (!SemanticReady) _ui.Error(Loc.T("Search.Title"), SemanticText);
    }

    /// <summary>Computes the missing meaning vectors in the background (local model).</summary>
    [RelayCommand]
    private async Task Embed()
    {
        if (IsBusy) return;
        IsBusy = true;
        Summary = Loc.T("Search.Embedding");
        try
        {
            var r = await Task.Run(() =>
            {
                using var lck = WorkspaceLock.Acquire(_state.Workspace, "desktop: meaning vectors");
                return Core.Semantic.SemanticService.ForWorkspace(_state.Repo).Run();
            });
            Summary = Loc.F("Search.Embedded", r.Embedded, r.Seconds);
        }
        catch (WorkspaceBusyException ex) { _ui.Error(Loc.T("Search.Title"), Loc.F("Common.WorkspaceBusy", ex.Holder)); Summary = ""; }
        catch (InvalidOperationException ex) { _ui.Error(Loc.T("Search.Title"), ex.Message); Summary = ""; }
        finally
        {
            IsBusy = false;
            await RefreshAsync();
        }
    }

    /// <summary>Reads the text of the attachments not read yet, in the background.</summary>
    [RelayCommand]
    private async Task ReadAttachments()
    {
        if (IsBusy) return;
        IsBusy = true;
        Summary = Loc.T("Search.ReadingAttachments");
        try
        {
            var r = await Task.Run(() =>
            {
                using var lck = WorkspaceLock.Acquire(_state.Workspace, "desktop: attachment text");
                return new Core.Attachments.AttachmentService(_state.Repo, _state.Workspace).Run();
            });
            Summary = Loc.F("Search.AttachmentsRead", r.Emails, r.Attachments, r.NewTexts);
        }
        catch (WorkspaceBusyException ex) { _ui.Error(Loc.T("Search.Title"), Loc.F("Common.WorkspaceBusy", ex.Holder)); Summary = ""; }
        finally
        {
            IsBusy = false;
            await RefreshAsync();
        }
    }

    /// <summary>Indexes the emails stored before search existed (once per workspace), in the background.</summary>
    [RelayCommand]
    private async Task BuildIndex()
    {
        if (IsBusy) return;
        IsBusy = true;
        Summary = Loc.T("Search.Indexing");
        try
        {
            await Task.Run(() =>
            {
                using var lck = WorkspaceLock.Acquire(_state.Workspace, "desktop: search index");
                new SearchService(_state.Repo).Rebuild();
            });
            Summary = Loc.T("Search.Indexed");
        }
        catch (WorkspaceBusyException ex) { _ui.Error(Loc.T("Search.Title"), Loc.F("Common.WorkspaceBusy", ex.Holder)); Summary = ""; }
        finally
        {
            IsBusy = false;
            await RefreshAsync();
        }
    }
}
