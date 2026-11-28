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

    public sealed record Option(string Value, string Label);

    public IReadOnlyList<Option> Groups { get; } =
    [
        new("", Loc.T("Search.AllGroups")), new("CLIENT", Loc.T("Group.Client")), new("PROJECT", Loc.T("Group.Project")),
        new("INTERNAL", Loc.T("Group.Internal")),
    ];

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
    [ObservableProperty] public partial string Client { get; set; } = "";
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
    public string ThreadInsight
    {
        get
        {
            if (Thread is null) return "";
            var i = new Core.Knowledge.InsightService(_state.Repo).Get(Thread.Thread.Id);
            if (i is null) return "";
            var parts = new[] { (Loc.T("Insight.Issue"), i.Issue), (Loc.T("Insight.Approach"), i.Approach), (Loc.T("Insight.Outcome"), i.Outcome) };
            return string.Join("\n", parts.Where(p => !string.IsNullOrWhiteSpace(p.Item2)).Select(p => $"{p.Item1}: {p.Item2}"));
        }
    }
    public string EmailSources => Email is null ? "" : string.Join("\n", Email.Sources.Select(s => $"{s.Pst} › {s.Folder}"));

    public SearchViewModel(AppState state, IUiDialogs ui)
    {
        _state = state;
        _ui = ui;
        state.WorkspaceChanged += () => { Results.Clear(); Clear(); Refresh(); };
        Refresh();
    }

    private WorkspaceOperations Ops => new(_state.Repo, _state.Workspace);

    public void Refresh()
    {
        IndexComplete = new SearchService(_state.Repo).IndexComplete;
        AttachmentsPending = new Core.Attachments.AttachmentService(_state.Repo, _state.Workspace).Progress().Pending;
        var sp = Core.Semantic.SemanticService.ForWorkspace(_state.Repo).Progress();
        SemanticReady = sp.ModelReady;
        SemanticPending = sp.Pending;
        SemanticText = !sp.ModelReady
            ? (sp.Problem is { } pr && !string.IsNullOrEmpty(Core.Setup.WorkspaceSettings.Get(_state.Repo, Core.Setup.WorkspaceSettings.SemanticModelDir)) ? pr : Loc.T("Search.SemanticOff"))
            : Loc.F("Search.SemanticOn", sp.Embedded, sp.Eligible, sp.Model);
        OnPropertyChanged(nameof(CanEmbed));
        OnPropertyChanged(nameof(NeedsModel));
        OnPropertyChanged(nameof(AttachmentsMissing));
        OnPropertyChanged(nameof(AttachmentsPendingText));
        var keep = HoldForAdd?.Id;
        OpenHolds.Clear();
        foreach (var h in new Core.Evidence.HoldService(_state.Repo).List(includeReleased: false)) OpenHolds.Add(h);
        HoldForAdd = OpenHolds.FirstOrDefault(h => h.Id == keep) ?? OpenHolds.FirstOrDefault();
    }

    /// <summary>Preserves the selected email, or the whole selected thread, under the chosen legal hold.</summary>
    [RelayCommand]
    private void AddToHold()
    {
        if (Selected is null) return;
        if (HoldForAdd is not { } hold) { _ui.Info("", Loc.T("Search.NoHold")); return; }
        try
        {
            var svc = new Core.Evidence.HoldService(_state.Repo);
            var r = Email is not null
                ? svc.Add(hold.Id, [Email.Id], null, null)
                : svc.Add(hold.Id, null, [Selected.ThreadId!.Value], null);
            _ui.Info("", r.EmailsAdded + r.ThreadsAdded == 0 ? Loc.F("Search.AlreadyHeld", hold.Name) : Loc.F("Search.Held", Selected.Citation, hold.Name));
        }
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

    private void LoadPage()
    {
        if (string.IsNullOrWhiteSpace(Query)) { Summary = Loc.T("Search.TypeSomething"); return; }
        try
        {
            var svc = new SearchService(_state.Repo);
            var filters = new SearchFilters(
                GroupFilter switch { "CLIENT" => ThreadGroup.Client, "PROJECT" => ThreadGroup.Project, "INTERNAL" => ThreadGroup.Internal, _ => null },
                Client, null, From?.Date is { } f ? DateTime.SpecifyKind(f, DateTimeKind.Utc) : null,
                To?.Date is { } t ? DateTime.SpecifyKind(t, DateTimeKind.Utc) : null, IncludeCold: IncludeCold);
            var sort = Sort switch { "newest" => SearchSort.Newest, "oldest" => SearchSort.Oldest, _ => SearchSort.Relevance };
            int total;
            if (Scope == 2)
            {
                var page = svc.SearchAttachments(Query, filters, sort, PageSize, _offset);
                total = page.Total;
                IndexComplete = page.IndexComplete;
                foreach (var h in page.Items)
                    Results.Add(new SearchResultItem
                    {
                        Title = h.FileName, Citation = h.Citation, EmailId = h.EmailId, ThreadId = h.ThreadId, AttachmentOrdinal = h.Ordinal,
                        Snippet = h.Snippet, Meta = $"{h.Subject} · {h.From} · {h.Sent:d}",
                    });
            }
            else if (Scope == 1 && UseMeaning && SemanticReady)
            {
                var page = Core.Semantic.SemanticService.ForWorkspace(_state.Repo).SearchThreads(Query, filters, keyword: true, semantic: true, PageSize, _offset);
                total = page.Total;
                IndexComplete = page.IndexComplete;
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
            }
            else if (Scope == 1)
            {
                var page = svc.SearchThreads(Query, filters, sort, PageSize, _offset);
                total = page.Total;
                IndexComplete = page.IndexComplete;
                foreach (var h in page.Items)
                    Results.Add(new SearchResultItem
                    {
                        Title = h.Subject, Citation = h.Citation, ThreadId = h.ThreadId, Snippet = h.Snippet,
                        Meta = $"{Entity(h.Group, h.Client, h.Project, h.Topic)} · {h.First:d} – {h.Last:d} · {Loc.F("Search.EmailCount", h.Emails)}",
                        Badge = h.Analysed ? Loc.T("Search.AiBadge") : null,
                    });
            }
            else
            {
                var page = svc.SearchEmails(Query, filters, sort, PageSize, _offset);
                total = page.Total;
                IndexComplete = page.IndexComplete;
                foreach (var h in page.Items)
                    Results.Add(new SearchResultItem
                    {
                        Title = h.Subject, Citation = h.Citation, EmailId = h.EmailId, ThreadId = h.ThreadId, Snippet = h.Snippet,
                        Meta = $"{h.From} · {h.Sent:g} · {Entity(h.Group, h.Client, h.Project, h.Topic)}",
                        Badge = h.Disposition is null ? null : h.Disposition == "KEEP" ? Loc.T("Search.Keep") : Loc.T("Search.Delete"),
                    });
            }
            _offset = Results.Count;
            CanLoadMore = _offset < total;
            Summary = total == 0 ? Loc.T("Search.NoResults") : Loc.F("Search.Count", total, Results.Count);
        }
        catch (ArgumentException ex) { Summary = ex.Message; }
    }

    /// <summary>Group of the thread in the reader, in the interface language.</summary>
    public string ThreadGroupText => Thread is null ? "" : Loc.T("Group." + Thread.Thread.Group switch
    {
        "CLIENT" => "Client", "PROJECT" => "Project", "INTERNAL" => "Internal", _ => "Unclassified",
    });

    private static string Entity(string group, string? client, string? project, string? topic) =>
        Loc.T("Group." + group switch { "CLIENT" => "Client", "PROJECT" => "Project", "INTERNAL" => "Internal", _ => "Unclassified" }) +
        (project is not null ? " › " + project : client is not null ? " › " + client : topic is not null ? " › " + topic : "");

    partial void OnSelectedChanged(SearchResultItem? value)
    {
        Clear();
        if (value is null) return;
        try
        {
            if (value.EmailId is { } id)
            {
                Email = Ops.GetEmail(id, 100_000);
                if (value.AttachmentOrdinal is { } ord)
                {
                    var a = Ops.Attachments.GetText(id, ord, 200_000);
                    AttachmentHeader = Loc.F("Search.AttachmentHeader", a.FileName, a.Status);
                    AttachmentBody = a.Text;
                }
            }
            else if (value.ThreadId is { } tid)
            {
                Thread = Ops.GetThread(tid, 0, 100, 20_000);
                foreach (var e in Thread.Emails)
                    ThreadEmailItems(e);
            }
        }
        catch (ArgumentException ex) { _ui.Error(Loc.T("Search.Title"), ex.Message); }
        NotifyDetail();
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
    private void PickModel()
    {
        var folder = _ui.PickFolder(Loc.T("Search.PickModel"), Path.Combine(_state.Workspace.Root, "models"));
        if (folder is null) return;
        try
        {
            var value = Core.Setup.WorkspaceSettings.Normalize(Core.Setup.WorkspaceSettings.Find(Core.Setup.WorkspaceSettings.SemanticModelDir), folder);
            _state.Repo.SetSetting(Core.Setup.WorkspaceSettings.SemanticModelDir, value);
            _state.Repo.RecordAudit("settings.update", "setting", Core.Setup.WorkspaceSettings.SemanticModelDir, value);
        }
        catch (ArgumentException ex) { _ui.Error(Loc.T("Search.Title"), ex.Message); }
        Refresh();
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
            Refresh();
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
            Refresh();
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
            Refresh();
        }
    }
}
