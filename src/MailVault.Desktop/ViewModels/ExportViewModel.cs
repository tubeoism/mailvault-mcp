using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailVault.Core;
using MailVault.Core.Data;
using MailVault.Core.Export;
using MailVault.Core.Ingestion;
using MailVault.Desktop.Services;

namespace MailVault.Desktop.ViewModels;

/// <summary>Step 4 — curated export, PST packaging, reports and workspace clean-up.</summary>
public sealed partial class ExportViewModel : ObservableObject
{
    private readonly AppState _state;
    private readonly IUiDialogs _ui;
    private readonly BackgroundLoader _loader = new();

    [ObservableProperty] public partial string OutputFolder { get; set; }
    [ObservableProperty] public partial bool ExtractAttachments { get; set; } = true;
    [ObservableProperty] public partial bool IncludePending { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AnalysedPercent))] public partial PipelineStats Stats { get; set; } = new();
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ExportCommand), nameof(PurgeCommand), nameof(ExportKeepCommand))]
    public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string ResultText { get; set; } = "";
    /// <summary>retention.purge_enabled: when DELETE emails are only hidden the purge button is off, with the reason shown.</summary>
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(PurgeCommand))] public partial bool PurgeAllowed { get; set; } = true;
    [ObservableProperty] public partial double ProgressValue { get; set; }

    public double AnalysedPercent => Stats.Threads == 0 ? 0 : 100.0 * Stats.ThreadsAnalyzed / Stats.Threads;

    /// <summary>Classification tree for the folder + Excel export: what is ticked is exported (all by default).</summary>
    public ObservableCollection<ExportTreeItem> Tree { get; } = [];
    [ObservableProperty] public partial string ScopeSummary { get; set; } = "";

    public ExportViewModel(AppState state, IUiDialogs ui)
    {
        _state = state;
        _ui = ui;
        OutputFolder = state.Workspace.OutputRoot;
        state.WorkspaceChanged += () => { OutputFolder = _state.Workspace.OutputRoot; Refresh(); };
    }

    [RelayCommand]
    public void Refresh() => UiTask.Forget(RefreshAsync());

    public Task RefreshAsync()
    {
        var repo = _state.Repo;
        return _loader.RunAsync("Export.Refresh", () => (Stats: repo.GetStats(), Tree: ExportTree.Build(repo),
            Purge: Core.Setup.WorkspaceSettings.GetBool(repo, Core.Setup.WorkspaceSettings.PurgeEnabled)), d =>
        {
            Stats = d.Stats;
            PurgeAllowed = d.Purge;
            ApplyTree(d.Tree);
        });
    }

    private void ApplyTree(IReadOnlyList<ExportTreeNode> nodes)
    {
        // Keep what the user unticked (and what was expanded) across refreshes.
        var unticked = Tree.SelectMany(t => t.Unticked()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var expanded = Tree.Where(t => t.IsExpanded).Select(t => t.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var t in Tree) t.Changed -= UpdateScopeSummary;
        Tree.Clear();
        foreach (var n in nodes)
        {
            var item = new ExportTreeItem(n, null);
            item.Restore(unticked);
            item.IsExpanded = expanded.Contains(item.Key);
            item.Changed += UpdateScopeSummary;
            Tree.Add(item);
        }
        UpdateScopeSummary();
    }

    private void UpdateScopeSummary()
    {
        var all = Tree.Sum(t => t.Threads);
        var chosen = Tree.Sum(Count);
        ScopeSummary = Tree.All(t => t.IsChecked == true) ? Loc.F("Export.ScopeAll", all) : Loc.F("Export.ScopeSome", chosen, all);

        static int Count(ExportTreeItem i) => i.IsChecked == true ? i.Threads : i.IsChecked == false ? 0 : i.Children.Sum(Count);
    }

    /// <summary>The ticked branches; null when everything is ticked (no filter).</summary>
    private IReadOnlyList<ExportScopeItem>? Scope()
    {
        if (Tree.All(t => t.IsChecked == true)) return null;
        var list = new List<ExportScopeItem>();
        foreach (var t in Tree) t.Collect(list);
        return list;
    }

    [RelayCommand]
    private void TickAll(string? value)
    {
        var on = value != "false";
        foreach (var t in Tree) t.IsChecked = on;
    }

    [RelayCommand]
    private void Browse()
    {
        if (_ui.PickFolder(Loc.T("Export.PickFolder"), OutputFolder) is { } f) OutputFolder = f;
    }

    private bool NotBusy() => !IsBusy;

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task ExportAsync()
    {
        var scope = Scope();
        if (scope is { Count: 0 }) { _ui.Info("", Loc.T("Export.ScopeNone")); return; }
        IsBusy = true;
        var progress = new Progress<PipelineProgress>(p => ProgressValue = p.Total > 0 ? 100.0 * p.Done / p.Total : 0);
        try
        {
            var options = new ExportOptions(OutputFolder, ExtractAttachments, IncludePending, scope);
            var (repo, ws) = (_state.Repo, _state.Workspace);
            var s = await Task.Run(() =>
            {
                using var jobLock = WorkspaceLock.Acquire(ws, "desktop: export");
                return new ExportService(repo, ws).Export(options, progress, CancellationToken.None);
            });
            var done = Loc.F("Export.FoldersDone", s.Threads, s.KeptEmails, s.DeletedEmails, s.PendingEmails)
                       + (s.AttachmentErrors > 0 ? " " + Loc.F("Export.AttachmentErrors", s.AttachmentErrors) : "");
            ResultText = done + $"\n{s.CatalogPath}\n{s.AuditPath}";
            ProgressValue = 100;
            _ui.Info("", done);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            _ui.Error(Loc.T("Export.FoldersTitle"), ex.Message);
        }
        finally { IsBusy = false; await RefreshAsync(); }
    }

    /// <summary>KEEP emails in the format the user picks: PST (Outlook) or mbox (Thunderbird, Apple Mail…).</summary>
    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task ExportKeepAsync()
    {
        var choice = _ui.Choose(Loc.T("Export.KeepTitle"), Loc.T("Export.KeepAsk"), Loc.T("Export.KeepContinue"),
            [(Loc.T("Export.FormatPst"), Loc.T("Export.FormatPstHelp")), (Loc.T("Export.FormatMbox"), Loc.T("Export.FormatMboxHelp"))]);
        if (choice == 0) await ExportPstAsync();
        else if (choice == 1) await ExportMboxAsync();
    }

    private async Task ExportPstAsync()
    {
        await RefreshAsync();
        if (Stats.Keep == 0 && !IncludePending) { _ui.Info("", Loc.T("Export.PstNothing")); return; }
        Directory.CreateDirectory(OutputFolder);
        if (_ui.SaveFile(Loc.T("Export.PstSaveTitle"), "Outlook Data File (*.pst)|*.pst", $"MailVault_Keep_{DateTime.Now:yyyyMMdd}.pst") is not { } path) return;
        IsBusy = true;
        var progress = new Progress<PipelineProgress>(p => ProgressValue = p.Total > 0 ? 100.0 * p.Done / p.Total : 0);
        try
        {
            var (repo, ws, pending) = (_state.Repo, _state.Workspace, IncludePending);
            var r = await Task.Run(() =>
            {
                using var jobLock = WorkspaceLock.Acquire(ws, "desktop: export PST");
                return new PstExportService(repo, ws).Export(new PstExportOptions(path, pending), progress, CancellationToken.None);
            });
            ResultText = Loc.F("Export.PstDone", r.Emails, r.Folders, r.Files.Count)
                         + (r.Skipped > 0 ? " " + Loc.F("Export.PstSkipped", r.Skipped) : "")
                         + "\n" + string.Join("\n", r.Files);
            ProgressValue = 100;
            _ui.Info("", Loc.F("Export.PstDone", r.Emails, r.Folders, r.Files.Count));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            _ui.Error(Loc.T("Export.PstTitle"), ex.Message);
        }
        finally { IsBusy = false; }
    }

    /// <summary>KEEP emails as .mbox files (Thunderbird, Apple Mail…), one per client / project / topic, in a new folder.</summary>
    private async Task ExportMboxAsync()
    {
        await RefreshAsync();
        if (Stats.Keep == 0 && !IncludePending) { _ui.Info("", Loc.T("Export.PstNothing")); return; }
        Directory.CreateDirectory(OutputFolder);
        if (_ui.PickFolder(Loc.T("Export.MboxPick"), OutputFolder) is not { } parent) return;
        var folder = Path.Combine(parent, $"MailVault_Keep_{DateTime.Now:yyyyMMdd_HHmm}_mbox");
        IsBusy = true;
        var progress = new Progress<PipelineProgress>(p => ProgressValue = p.Total > 0 ? 100.0 * p.Done / p.Total : 0);
        try
        {
            var (repo, ws, pending) = (_state.Repo, _state.Workspace, IncludePending);
            var r = await Task.Run(() =>
            {
                using var jobLock = WorkspaceLock.Acquire(ws, "desktop: export mbox");
                return new MboxExportService(repo, ws).Export(new MboxExportOptions(folder, pending), progress, CancellationToken.None);
            });
            ResultText = Loc.F("Export.MboxDone", r.Emails, r.Files) + (r.Skipped > 0 ? " " + Loc.F("Export.PstSkipped", r.Skipped) : "") + "\n" + r.Folder;
            ProgressValue = 100;
            _ui.Info("", Loc.F("Export.MboxDone", r.Emails, r.Files));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            _ui.Error(Loc.T("Export.MboxTitle"), ex.Message);
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private void OpenOutput()
    {
        Directory.CreateDirectory(OutputFolder);
        _ui.OpenPath(OutputFolder);
    }

    private bool CanPurge() => !IsBusy && PurgeAllowed;

    /// <summary>Backs up the database (a full copy) and deletes the DELETE emails' files: long, so it runs in the background.</summary>
    [RelayCommand(CanExecute = nameof(CanPurge))]
    private async Task Purge()
    {
        await RefreshAsync();
        if (Stats.Delete == 0) { _ui.Info("", Loc.T("Export.PurgeNothing")); return; }
        if (Stats.ThreadsPending > 0 && !_ui.Confirm(Loc.T("Export.PurgeTitle"), Loc.F("Export.PurgePending", Stats.ThreadsPending)))
            return;
        // two confirmations, as the help and the cleanup skill promise: what will go, then a last explicit yes
        if (!_ui.Confirm(Loc.T("Export.PurgeConfirmTitle"), Loc.F("Export.PurgeConfirm", Stats.Delete, _state.Workspace.StoreRoot))
            || !_ui.Confirm(Loc.T("Export.PurgeConfirmTitle"), Loc.F("Export.PurgeFinal", Stats.Delete)))
            return;
        PurgeResult n;
        IsBusy = true;
        ResultText = Loc.T("Export.Purging");
        try
        {
            var (repo, ws) = (_state.Repo, _state.Workspace);
            n = await Task.Run(() =>
            {
                using var jobLock = WorkspaceLock.Acquire(ws, "desktop: purge");
                using var perf = Core.Diagnostics.Perf.Measure("Export.Purge");
                return new ExportService(repo, ws).PurgeDeleted();
            });
        }
        catch (WorkspaceBusyException ex) { _ui.Error(Loc.T("Export.PurgeTitle"), Loc.F("Common.WorkspaceBusy", ex.Holder)); ResultText = ""; return; }
        catch (Exception ex) when (SqliteBusy.IsBusy(ex)) { UiTask.ShowBusy(_ui, Loc.T("Export.PurgeTitle"), _state.Workspace, ex); ResultText = ""; return; }
        catch (InvalidOperationException) { _ui.Error(Loc.T("Export.PurgeTitle"), Loc.T("Export.PurgeDisabled")); ResultText = ""; return; }
        finally { IsBusy = false; }
        ResultText = Loc.F("Export.Purged", n.Purged) + (n.Failed > 0 ? " " + Loc.F("Export.PurgeFailed", n.Failed) : "");
        _ui.Info("", ResultText);
        await RefreshAsync();
    }
}
