using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailVault.Core;
using MailVault.Core.Analysis;
using MailVault.Core.Data;
using MailVault.Core.Domain;
using MailVault.Core.Ingestion;
using MailVault.Desktop.Services;
using MailVault.Ingestion;

namespace MailVault.Desktop.ViewModels;

public sealed record GroupFilterOption(ThreadGroup? Value, string Label);

/// <summary>Step 1 — sources and scan (ingest → dedupe → threads → classify).</summary>
public sealed partial class IngestViewModel : ObservableObject
{
    private readonly AppState _state;
    private readonly SourceListViewModel _sources;
    private readonly IUiDialogs _ui;
    private CancellationTokenSource? _cts;
    private readonly PauseToken _pause = new();
    private readonly BackgroundLoader _loader = new();
    private readonly BackgroundLoader _estimate = new();

    public ObservableCollection<SourceInfo> Sources { get; } = [];
    /// <summary>The totals row under the per-file results.</summary>
    [ObservableProperty] public partial string SourcesTotal { get; set; } = "";

    /// <summary>The sources to read (shown on this page above the scan progress).</summary>
    public SourceListViewModel SourceList => _sources;

    public static IReadOnlyList<GroupFilterOption> GroupFilterOptions { get; } =
    [
        new(null, Loc.T("Filter.AllGroups")),
        new(ThreadGroup.Client, Loc.T("Group.Client")),
        new(ThreadGroup.Project, Loc.T("Group.Project")),
        new(ThreadGroup.Internal, Loc.T("Group.Internal")),
    ];

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ScanCommand), nameof(ReclassifyCommand), nameof(VerifyCommand), nameof(CancelCommand), nameof(PauseCommand))]
    public partial bool IsBusy { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PauseLabel), nameof(PauseIcon))] public partial bool IsPaused { get; set; }
    [ObservableProperty] public partial double ProgressValue { get; set; }
    [ObservableProperty] public partial bool ProgressIndeterminate { get; set; }
    [ObservableProperty] public partial string ProgressText { get; set; } = Loc.T("Ingest.Ready");
    [ObservableProperty] public partial PipelineStats Stats { get; set; } = new();
    [ObservableProperty] public partial string EstimateText { get; set; } = "";
    [ObservableProperty] public partial GroupFilterOption SelectedGroupFilter { get; set; } = GroupFilterOptions[0];

    public string PauseLabel => Loc.T(IsPaused ? "Ingest.Resume" : "Ingest.Pause");
    public MaterialDesignThemes.Wpf.PackIconKind PauseIcon => IsPaused ? MaterialDesignThemes.Wpf.PackIconKind.Play : MaterialDesignThemes.Wpf.PackIconKind.Pause;

    public IngestViewModel(AppState state, SourceListViewModel sources, IUiDialogs ui)
    {
        _state = state;
        _sources = sources;
        _ui = ui;
        state.WorkspaceChanged += Refresh;
    }

    partial void OnSelectedGroupFilterChanged(GroupFilterOption value) => UpdateEstimate();

    /// <summary>Reloads sources and statistics in the background, then the AI estimate.</summary>
    [RelayCommand]
    public void Refresh() => _loader.Start("Ingest.Refresh", Load, Apply);

    public Task RefreshAsync() => _loader.RunAsync("Ingest.Refresh", Load, Apply);

    private (IReadOnlyList<SourceInfo> Sources, PipelineStats Stats) Load()
    {
        var repo = _state.Repo;
        return (repo.GetSources().ToList(), repo.GetStats());
    }

    private void Apply((IReadOnlyList<SourceInfo> Sources, PipelineStats Stats) loaded)
    {
        Sources.Clear();
        foreach (var s in loaded.Sources) Sources.Add(s);
        var l = loaded.Sources;
        SourcesTotal = Loc.F("Ingest.Totals", l.Count, l.Sum(s => s.SizeGb), l.Sum(s => s.TotalItems), l.Sum(s => s.ProcessedItems),
            l.Sum(s => s.DuplicateItems), l.Sum(s => s.SkippedItems), l.Sum(s => s.ErrorItems), l.Count(s => s.Status == "done"));
        Stats = loaded.Stats;
        UpdateEstimate();
    }

    private void UpdateEstimate()
    {
        var group = SelectedGroupFilter?.Value;
        var repo = _state.Repo;
        _estimate.Start("Ingest.Estimate", () => new AnalysisService(repo).Estimate(group),
            est => EstimateText = Loc.F("Ingest.EstimateMcp", est.Threads, est.Emails, est.InputTokens / 1000));
    }

    private bool CanStart() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task ScanAsync()
    {
        var files = await Task.Run(_sources.FilesToScan);
        if (files.Count == 0) { _ui.Info("", Loc.T("Ingest.NoSources")); return; }
        await RunAsync(async (progress, ct) =>
        {
            var pipeline = new IngestionPipeline(_state.Repo, _state.Workspace, new MailSourceFactory());
            await pipeline.IngestAsync(files, progress, _pause, ct);
            pipeline.BuildThreads(progress);
            pipeline.Classify(progress, ct);
        });
        var failed = Sources.Where(s => s.Status is "failed" or "partial").ToList();
        if (failed.Count > 0)
            _ui.Error(Loc.T("Ingest.SomeFailed"), string.Join("\n\n", failed.Select(f => $"{System.IO.Path.GetFileName(f.Path)}: {f.LastError}")));
        else
            _ui.Info("", Loc.F("Ingest.ScanDone", Stats.Emails, Stats.Threads));
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task ReclassifyAsync()
    {
        await RunAsync((progress, ct) =>
        {
            var pipeline = new IngestionPipeline(_state.Repo, _state.Workspace, new MailSourceFactory());
            pipeline.BuildThreads(progress);
            pipeline.Classify(progress, ct);
            return Task.CompletedTask;
        });
        _ui.Info("", Loc.F("Ingest.ReclassifyDone", Stats.Client, Stats.Project, Stats.Internal));
    }

    [ObservableProperty] public partial string VerifyText { get; set; } = "";
    [ObservableProperty] public partial string? VerifyReportPath { get; set; }

    /// <summary>Integrity check (read-only): reconciles every PST folder with the store and checks threads/AI coverage.</summary>
    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task VerifyAsync()
    {
        IsBusy = true;
        ProgressIndeterminate = true;
        ProgressText = Loc.T("Ingest.Verifying");
        try
        {
            var path = System.IO.Path.Combine(_state.Workspace.OutputRoot, $"Reconciliation_Report_{DateTime.Now:yyyyMMdd_HHmm}.xlsx");
            var report = await Task.Run(() =>
            {
                var r = new MailVault.Core.Integrity.IntegrityService(_state.Repo, _state.Workspace, new MailSourceFactory())
                    .Run(new MailVault.Core.Integrity.IntegrityOptions(LiveSources: true));
                MailVault.Core.Integrity.IntegrityService.WriteWorkbook(r, path);
                return r;
            });
            var lines = report.Checks.Where(c => c.Count > 0)
                .Select(c => $"{(c.Severity == MailVault.Core.Integrity.CheckSeverity.Info ? "•" : "⚠")} {Localized(c.Description)}: {c.Count:N0}");
            VerifyText = (report.IsClean ? Loc.T("Ingest.VerifyClean") : Loc.T("Ingest.VerifyProblems")) + "\n" + string.Join("\n", lines);
            VerifyReportPath = path;
            ProgressText = report.IsClean ? Loc.T("Ingest.VerifyClean") : Loc.T("Ingest.VerifyProblems");
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            _state.Workspace.Log("app", ex.ToString());
            _ui.Error(Loc.T("App.ErrorTitle"), ex.Message);
        }
        finally
        {
            IsBusy = false;
            ProgressIndeterminate = false;
            await RefreshAsync();
        }
    }

    /// <summary>Integrity checks describe themselves as "Vietnamese / English": show the half for the interface language.</summary>
    private static string Localized(string bilingual)
    {
        var parts = bilingual.Split(" / ", 2);
        return parts.Length < 2 ? bilingual : Loc.Language == "vi" ? parts[0] : parts[1];
    }

    [RelayCommand]
    private void OpenVerifyReport()
    {
        if (VerifyReportPath is { } p && System.IO.File.Exists(p)) _ui.OpenPath(p);
    }

    [RelayCommand]
    private Task RetryFailed() => RetryFailedAsync();

    /// <summary>Threads whose AI analysis failed go back in the queue (also used by the overview).</summary>
    public async Task RetryFailedAsync()
    {
        if (!await UiTask.TryWriteAsync(_ui, Loc.T("App.ErrorTitle"), _state.Workspace, "Ingest.RetryFailed", () => _state.Repo.ResetFailed())) return;
        await RefreshAsync();
        _ui.Info("", Loc.T("Ingest.RetryQueued"));
    }

    private bool CanControl() => IsBusy;

    [RelayCommand(CanExecute = nameof(CanControl))]
    private void Pause()
    {
        if (_pause.IsPaused) { _pause.Resume(); IsPaused = false; }
        else { _pause.Pause(); IsPaused = true; ProgressText = Loc.T("Ingest.Paused"); }
    }

    [RelayCommand(CanExecute = nameof(CanControl))]
    private void Cancel()
    {
        _pause.Resume();
        IsPaused = false;
        _cts?.Cancel();
    }

    private static string StageLabel(string stage) => stage switch
    {
        "ingest" => Loc.T("Stage.Ingest"),
        "thread" => Loc.T("Stage.Thread"),
        "classify" => Loc.T("Stage.Classify"),
        "analyze" => Loc.T("Stage.Analyze"),
        _ => stage,
    };

    private async Task RunAsync(Func<Progress<PipelineProgress>, CancellationToken, Task> work)
    {
        IsBusy = true;
        _cts = new CancellationTokenSource();
        var progress = new Progress<PipelineProgress>(p =>
        {
            ProgressIndeterminate = p.Total == 0;
            ProgressValue = p.Total > 0 ? Math.Min(100, 100.0 * p.Done / p.Total) : 0;
            // Only the ingest stage carries a language-neutral detail (file › folder); other stages use counters.
            var detail = p.Stage == "ingest" ? " — " + p.Detail : "";
            ProgressText = p.Total > 0
                ? $"{StageLabel(p.Stage)}: {p.Done:N0} / {p.Total:N0}{detail}"
                : $"{StageLabel(p.Stage)}…{detail}";
        });
        try
        {
            using var jobLock = WorkspaceLock.Acquire(_state.Workspace, "desktop: scan/analyse");
            await Task.Run(() => work(progress, _cts.Token));
        }
        catch (OperationCanceledException) { ProgressText = Loc.T("Ingest.Cancelled"); }
        catch (WorkspaceBusyException ex)
        {
            ProgressText = Loc.F("Common.WorkspaceBusy", ex.Holder);
            _ui.Error(Loc.T("App.ErrorTitle"), ProgressText);
        }
        catch (Exception ex)
        {
            _state.Workspace.Log("app", ex.ToString());
            _ui.Error(Loc.T("App.ErrorTitle"), ex.Message);
        }
        finally
        {
            IsBusy = false;
            ProgressIndeterminate = false;
            _cts.Dispose();
            _cts = null;
            await RefreshAsync();
        }
    }
}
