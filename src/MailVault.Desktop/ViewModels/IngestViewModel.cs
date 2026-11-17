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

/// <summary>Step 2 — scan (ingest → dedupe → threads → classify) and AI analysis.</summary>
public sealed partial class IngestViewModel : ObservableObject
{
    private readonly AppState _state;
    private readonly SourceRulesViewModel _sources;
    private readonly IUiDialogs _ui;
    private CancellationTokenSource? _cts;
    private readonly PauseToken _pause = new();

    public ObservableCollection<SourceInfo> Sources { get; } = [];

    public static IReadOnlyList<GroupFilterOption> GroupFilterOptions { get; } =
    [
        new(null, Loc.T("Filter.AllGroups")),
        new(ThreadGroup.Client, Loc.T("Group.Client")),
        new(ThreadGroup.Project, Loc.T("Group.Project")),
        new(ThreadGroup.Internal, Loc.T("Group.Internal")),
    ];

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ScanCommand), nameof(ReclassifyCommand), nameof(AnalyzeCommand), nameof(CancelCommand), nameof(PauseCommand))]
    public partial bool IsBusy { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PauseLabel), nameof(PauseIcon))] public partial bool IsPaused { get; set; }
    [ObservableProperty] public partial double ProgressValue { get; set; }
    [ObservableProperty] public partial bool ProgressIndeterminate { get; set; }
    [ObservableProperty] public partial string ProgressText { get; set; } = Loc.T("Ingest.Ready");
    [ObservableProperty] public partial PipelineStats Stats { get; set; } = new();
    [ObservableProperty] public partial string EstimateText { get; set; } = "";
    [ObservableProperty] public partial GroupFilterOption SelectedGroupFilter { get; set; } = GroupFilterOptions[0];
    [ObservableProperty] public partial int AnalyzeLimit { get; set; }

    public string PauseLabel => Loc.T(IsPaused ? "Ingest.Resume" : "Ingest.Pause");
    public MaterialDesignThemes.Wpf.PackIconKind PauseIcon => IsPaused ? MaterialDesignThemes.Wpf.PackIconKind.Play : MaterialDesignThemes.Wpf.PackIconKind.Pause;
    public bool IsMcpMode => _state.Settings.Provider == AiProvider.ClaudeTeamsMcp;

    public IngestViewModel(AppState state, SourceRulesViewModel sources, IUiDialogs ui)
    {
        _state = state;
        _sources = sources;
        _ui = ui;
        state.WorkspaceChanged += Refresh;
        Refresh();
    }

    partial void OnSelectedGroupFilterChanged(GroupFilterOption value) => UpdateEstimate();

    [RelayCommand]
    public void Refresh()
    {
        Sources.Clear();
        foreach (var s in _state.Repo.GetSources()) Sources.Add(s);
        Stats = _state.Repo.GetStats();
        OnPropertyChanged(nameof(IsMcpMode));
        UpdateEstimate();
    }

    private void UpdateEstimate()
    {
        var settings = _state.Settings.ToProviderSettings();
        var est = new AnalysisService(_state.Repo).Estimate(settings, SelectedGroupFilter?.Value);
        EstimateText = settings.Provider == AiProvider.ClaudeTeamsMcp
            ? Loc.F("Ingest.EstimateMcp", est.Threads, est.Emails, est.InputTokens / 1000)
            : Loc.F("Ingest.Estimate", est.Threads, est.Emails, est.InputTokens / 1000, est.OutputTokens / 1000, est.UsdCost, settings.Model);
    }

    private bool CanStart() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task ScanAsync()
    {
        var files = _sources.SelectedSources();
        if (files.Count == 0) { _ui.Info("", Loc.T("Ingest.NoSources")); return; }
        await RunAsync(async (progress, ct) =>
        {
            var pipeline = new IngestionPipeline(_state.Repo, _state.Workspace, new PstMailSourceFactory());
            await pipeline.IngestAsync(files, progress, _pause, ct);
            pipeline.BuildThreads(progress);
            pipeline.Classify(progress, ct);
        });
        var failed = _state.Repo.GetSources().Where(s => s.Status is "failed" or "partial").ToList();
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
            var pipeline = new IngestionPipeline(_state.Repo, _state.Workspace, new PstMailSourceFactory());
            pipeline.BuildThreads(progress);
            pipeline.Classify(progress, ct);
            return Task.CompletedTask;
        });
        _ui.Info("", Loc.F("Ingest.ReclassifyDone", Stats.Client, Stats.Project, Stats.Internal));
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task AnalyzeAsync()
    {
        var settings = _state.Settings.ToProviderSettings();
        if (settings.Provider == AiProvider.ClaudeTeamsMcp)
        {
            _ui.Error(Loc.T("Ingest.McpTitle"), Loc.T("Ingest.McpHowTo"));
            return;
        }
        if (Stats.Threads == 0) { _ui.Info("", Loc.T("Ingest.NoThreads")); return; }
        UpdateEstimate();
        if (!_ui.Confirm(Loc.T("Ingest.AnalyzeConfirmTitle"), Loc.F("Ingest.AnalyzeConfirm", EstimateText, settings.Provider))) return;

        Microsoft.Extensions.AI.IChatClient client;
        try { client = ChatClientFactory.Create(settings); }
        catch (InvalidOperationException ex) { _ui.Error(Loc.T("Ingest.AnalyzeConfirmTitle"), ex.Message); return; }

        AnalysisRunResult? result = null;
        await RunAsync(async (progress, ct) =>
        {
            using (client)
                result = await new AnalysisService(_state.Repo).RunAsync(new ChatClientThreadAnalyzer(client, settings),
                    settings.MaxParallel, SelectedGroupFilter?.Value, progress, _pause, ct, AnalyzeLimit > 0 ? AnalyzeLimit : null);
        });
        if (result is null) return;
        if (result.StoppedByQuota)
        {
            ProgressText = Loc.F("Ingest.QuotaStopped", result.Succeeded, result.StoppedReason);
            _ui.Error(Loc.T("Ingest.QuotaTitle"), ProgressText);
        }
        else
        {
            ProgressText = Loc.F("Ingest.AnalyzeDone", result.Succeeded, result.Failed);
            _ui.Info("", ProgressText);
        }
    }

    [RelayCommand]
    private void RetryFailed()
    {
        _state.Repo.ResetFailed();
        Refresh();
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
            Refresh();
        }
    }
}
