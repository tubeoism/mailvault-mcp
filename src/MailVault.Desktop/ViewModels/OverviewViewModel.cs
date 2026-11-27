using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailVault.Core.Data;
using MailVault.Core.Setup;
using MailVault.Desktop.Services;

namespace MailVault.Desktop.ViewModels;

/// <summary>Pages of the navigation rail, in order.</summary>
public static class Tabs
{
    public const int Overview = 0, Sources = 1, Rules = 2, Review = 3, Export = 4, Search = 5, Profiles = 6, Evidence = 7, Settings = 8;
}

/// <summary>Where a setup step is done: a page, and for the settings page the section.</summary>
public sealed record StepTarget(int Tab, int? Section = null);

/// <summary>One setup step (detail list).</summary>
public sealed class SetupStepRow
{
    public required string Id { get; init; }
    public required SetupStepState State { get; init; }
    public required bool Required { get; init; }
    public required bool CanAcknowledge { get; init; }
    public required StepTarget Target { get; init; }

    public string Title => Loc.T("Setup.Step." + Id);
    public string Description => Loc.T("Setup.Desc." + Id);
    public string StateText => Loc.T("Setup.State." + State) + (Required ? "" : " · " + Loc.T("Setup.Optional"));
    public bool IsDone => State is SetupStepState.Done or SetupStepState.Skipped;
    public bool IsAttention => State == SetupStepState.Attention;
    public bool IsPending => State == SetupStepState.Pending;
    public bool CanSkip => CanAcknowledge && !Required && State == SetupStepState.Pending;
}

/// <summary>One of the four stages of the workflow, with its steps.</summary>
public sealed class SetupStage
{
    public required int Number { get; init; }
    public required string Id { get; init; }
    public required IReadOnlyList<SetupStepRow> Steps { get; init; }
    public bool IsCurrent { get; init; }

    public string Title => Loc.T($"Stage.{Id}");
    public bool IsDone => Steps.Where(s => s.Required).All(s => s.IsDone);
    public bool IsAttention => Steps.Any(s => s.IsAttention);
    public string Progress => Loc.F("Stage.Progress", Steps.Count(s => s.IsDone), Steps.Count);
}

/// <summary>
/// Overview (start page): where the archive stands in four stages, the one next thing to do, and the key figures. The
/// full list of steps is folded away. Steps come from the same status the AI sees (get_setup_status).
/// </summary>
public sealed partial class OverviewViewModel : ObservableObject
{
    private readonly AppState _state;
    private readonly IUiDialogs _ui;
    private readonly IngestViewModel _ingest;

    /// <summary>Set by the shell: opens a page (and a section of the settings page).</summary>
    public Action<StepTarget>? Navigate { get; set; }

    public ObservableCollection<SetupStage> Stages { get; } = [];

    [ObservableProperty] public partial PipelineStats Stats { get; set; } = new();
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasNext))] public partial SetupStepRow? Next { get; set; }
    [ObservableProperty] public partial bool Complete { get; set; }
    [ObservableProperty] public partial string AiPendingText { get; set; } = "";

    public bool HasNext => Next is not null;
    public bool HasFailed => Stats.ThreadsFailed > 0;
    public double AnalysedPercent => Stats.Threads == 0 ? 0 : 100.0 * Stats.ThreadsAnalyzed / Stats.Threads;

    private static readonly (string Stage, string[] Steps)[] StageMap =
    [
        ("Setup", [SetupStatus.Firm, SetupStatus.InternalDomains, SetupStatus.Threshold, SetupStatus.Retention]),
        ("Scan", [SetupStatus.Scan, SetupStatus.SearchIndex, SetupStatus.AttachmentText]),
        ("Group", [SetupStatus.TagDomains, SetupStatus.Projects, SetupStatus.ServiceLines]),
        ("Ai", [SetupStatus.Analysis, SetupStatus.Insights, SetupStatus.Semantic]),
    ];

    public OverviewViewModel(AppState state, IUiDialogs ui, IngestViewModel ingest)
    {
        _state = state;
        _ui = ui;
        _ingest = ingest;
        state.WorkspaceChanged += Refresh;
        Refresh();
    }

    public static StepTarget TargetOf(string stepId) => stepId switch
    {
        SetupStatus.Firm => new(Tabs.Settings, SettingsViewModel.GeneralSection),
        SetupStatus.Threshold or SetupStatus.Retention => new(Tabs.Settings, SettingsViewModel.KeepSection),
        SetupStatus.Analysis => new(Tabs.Settings, SettingsViewModel.AiSection),
        SetupStatus.SearchIndex or SetupStatus.AttachmentText or SetupStatus.Semantic => new(Tabs.Settings, SettingsViewModel.AdvancedSection),
        SetupStatus.Scan => new(Tabs.Sources),
        SetupStatus.ServiceLines or SetupStatus.Insights => new(Tabs.Profiles),
        _ => new(Tabs.Rules),
    };

    [RelayCommand]
    public void Refresh()
    {
        var repo = _state.Repo;
        var report = SetupStatus.Compute(repo);
        var rows = report.Steps.ToDictionary(s => s.Id, s => new SetupStepRow
        {
            Id = s.Id, State = s.State, Required = s.Required, CanAcknowledge = s.CanAcknowledge, Target = TargetOf(s.Id),
        });
        Next = report.Next is { } n && rows.TryGetValue(n.Id, out var next) ? next : null;
        Complete = report.Complete;

        Stages.Clear();
        var number = 1;
        foreach (var (stage, ids) in StageMap)
        {
            var steps = ids.Where(rows.ContainsKey).Select(id => rows[id]).ToList();
            Stages.Add(new SetupStage { Number = number++, Id = stage, Steps = steps, IsCurrent = Next is not null && steps.Contains(Next) });
        }

        Stats = repo.GetStats();
        AiPendingText = Loc.F("Overview.AiPending", Stats.ThreadsPending, Stats.ThreadsFailed);
        OnPropertyChanged(nameof(AnalysedPercent));
        OnPropertyChanged(nameof(HasFailed));
    }

    [RelayCommand]
    private void Open(SetupStepRow? row)
    {
        if (row is not null) Navigate?.Invoke(row.Target);
    }

    [RelayCommand]
    private void OpenNext()
    {
        if (Next is not null) Navigate?.Invoke(Next.Target);
    }

    [RelayCommand]
    private void Skip(SetupStepRow? row)
    {
        if (row is null) return;
        try { SetupStatus.Acknowledge(_state.Repo, row.Id, "skipped"); }
        catch (ArgumentException ex) { _ui.Error(row.Title, ex.Message); }
        Refresh();
    }

    /// <summary>Threads whose AI analysis failed are put back in the queue.</summary>
    [RelayCommand]
    private void RetryFailed()
    {
        _ingest.RetryFailedCommand.Execute(null);
        Refresh();
    }

    [RelayCommand]
    private void OpenReview() => Navigate?.Invoke(new StepTarget(Tabs.Review));

    [RelayCommand]
    private void OpenExport() => Navigate?.Invoke(new StepTarget(Tabs.Export));

    [RelayCommand]
    private void OpenConnect() => Navigate?.Invoke(new StepTarget(Tabs.Settings, SettingsViewModel.AiSection));
}
