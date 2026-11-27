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

    [ObservableProperty] public partial string OutputFolder { get; set; }
    [ObservableProperty] public partial bool ExtractAttachments { get; set; } = true;
    [ObservableProperty] public partial bool IncludePending { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AnalysedPercent))] public partial PipelineStats Stats { get; set; } = new();
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ExportCommand), nameof(PurgeCommand), nameof(ExportPstCommand))]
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
        Refresh();
    }

    [RelayCommand]
    public void Refresh() => Stats = _state.Repo.GetStats();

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
            using var jobLock = WorkspaceLock.Acquire(_state.Workspace, "desktop: export");
            var s = await Task.Run(() => new ExportService(_state.Repo, _state.Workspace).Export(options, progress, CancellationToken.None));
            ResultText = Loc.F("Export.FoldersDone", s.Threads, s.KeptEmails, s.DeletedEmails, s.PendingEmails) + $"\n{s.CatalogPath}\n{s.AuditPath}";
            ProgressValue = 100;
            _ui.Info("", Loc.F("Export.FoldersDone", s.Threads, s.KeptEmails, s.DeletedEmails, s.PendingEmails));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            _ui.Error(Loc.T("Export.FoldersTitle"), ex.Message);
        }
        finally { IsBusy = false; Refresh(); }
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task ExportPstAsync()
    {
        Refresh();
        if (Stats.Keep == 0 && !IncludePending) { _ui.Info("", Loc.T("Export.PstNothing")); return; }
        Directory.CreateDirectory(OutputFolder);
        if (_ui.SaveFile(Loc.T("Export.PstSaveTitle"), "Outlook Data File (*.pst)|*.pst", $"MailVault_Keep_{DateTime.Now:yyyyMMdd}.pst") is not { } path) return;
        IsBusy = true;
        var progress = new Progress<PipelineProgress>(p => ProgressValue = p.Total > 0 ? 100.0 * p.Done / p.Total : 0);
        try
        {
            using var jobLock = WorkspaceLock.Acquire(_state.Workspace, "desktop: export PST");
            var r = await Task.Run(() => new PstExportService(_state.Repo, _state.Workspace)
                .Export(new PstExportOptions(path, IncludePending), progress, CancellationToken.None));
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

    [RelayCommand]
    private void OpenOutput()
    {
        Directory.CreateDirectory(OutputFolder);
        _ui.OpenPath(OutputFolder);
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private void Purge()
    {
        Refresh();
        if (Stats.Delete == 0) { _ui.Info("", Loc.T("Export.PurgeNothing")); return; }
        if (Stats.ThreadsPending > 0 && !_ui.Confirm(Loc.T("Export.PurgeTitle"), Loc.F("Export.PurgePending", Stats.ThreadsPending)))
            return;
        if (!_ui.Confirm(Loc.T("Export.PurgeConfirmTitle"), Loc.F("Export.PurgeConfirm", Stats.Delete, _state.Workspace.StoreRoot)))
            return;
        int n;
        try
        {
            using var jobLock = WorkspaceLock.Acquire(_state.Workspace, "desktop: purge");
            n = new ExportService(_state.Repo, _state.Workspace).PurgeDeleted();
        }
        catch (WorkspaceBusyException ex) { _ui.Error(Loc.T("Export.PurgeTitle"), Loc.F("Common.WorkspaceBusy", ex.Holder)); return; }
        catch (InvalidOperationException) { _ui.Error(Loc.T("Export.PurgeTitle"), Loc.T("Export.PurgeDisabled")); return; }
        ResultText = Loc.F("Export.Purged", n);
        _ui.Info("", ResultText);
        Refresh();
    }
}
