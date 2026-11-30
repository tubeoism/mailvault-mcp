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
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ExportCommand), nameof(PurgeCommand), nameof(ExportPstCommand), nameof(ExportMboxCommand))]
    public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string ResultText { get; set; } = "";
    [ObservableProperty] public partial double ProgressValue { get; set; }

    public double AnalysedPercent => Stats.Threads == 0 ? 0 : 100.0 * Stats.ThreadsAnalyzed / Stats.Threads;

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
        return _loader.RunAsync("Export.Refresh", repo.GetStats, s => Stats = s);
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
        IsBusy = true;
        var progress = new Progress<PipelineProgress>(p => ProgressValue = p.Total > 0 ? 100.0 * p.Done / p.Total : 0);
        try
        {
            var options = new ExportOptions(OutputFolder, ExtractAttachments, IncludePending);
            var (repo, ws) = (_state.Repo, _state.Workspace);
            var s = await Task.Run(() =>
            {
                using var jobLock = WorkspaceLock.Acquire(ws, "desktop: export");
                return new ExportService(repo, ws).Export(options, progress, CancellationToken.None);
            });
            ResultText = Loc.F("Export.FoldersDone", s.Threads, s.KeptEmails, s.DeletedEmails, s.PendingEmails) + $"\n{s.CatalogPath}\n{s.AuditPath}";
            ProgressValue = 100;
            _ui.Info("", Loc.F("Export.FoldersDone", s.Threads, s.KeptEmails, s.DeletedEmails, s.PendingEmails));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            _ui.Error(Loc.T("Export.FoldersTitle"), ex.Message);
        }
        finally { IsBusy = false; await RefreshAsync(); }
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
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
    [RelayCommand(CanExecute = nameof(NotBusy))]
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

    /// <summary>Backs up the database (a full copy) and deletes the DELETE emails' files: long, so it runs in the background.</summary>
    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task Purge()
    {
        await RefreshAsync();
        if (Stats.Delete == 0) { _ui.Info("", Loc.T("Export.PurgeNothing")); return; }
        if (Stats.ThreadsPending > 0 && !_ui.Confirm(Loc.T("Export.PurgeTitle"), Loc.F("Export.PurgePending", Stats.ThreadsPending)))
            return;
        if (!_ui.Confirm(Loc.T("Export.PurgeConfirmTitle"), Loc.F("Export.PurgeConfirm", Stats.Delete, _state.Workspace.StoreRoot)))
            return;
        int n;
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
        ResultText = Loc.F("Export.Purged", n);
        _ui.Info("", ResultText);
        await RefreshAsync();
    }
}
