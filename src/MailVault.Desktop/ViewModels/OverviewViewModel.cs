using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailVault.Core.Data;
using MailVault.Core.Setup;
using MailVault.Desktop.Services;

namespace MailVault.Desktop.ViewModels;

/// <summary>One line of the setup checklist.</summary>
public sealed class SetupStepRow
{
    public required string Id { get; init; }
    public required int Number { get; init; }
    public required SetupStepState State { get; init; }
    public required bool Required { get; init; }
    public required bool CanAcknowledge { get; init; }
    /// <summary>Page that holds the step (null = done on the overview itself).</summary>
    public int? Tab { get; init; }

    public string Title => Loc.T("Setup.Step." + Id);
    public string Description => Loc.T("Setup.Desc." + Id);
    public string StateText => Loc.T("Setup.State." + State) + (Required ? "" : " · " + Loc.T("Setup.Optional"));
    public bool IsDone => State is SetupStepState.Done or SetupStepState.Skipped;
    public bool IsAttention => State == SetupStepState.Attention;
    public bool IsPending => State == SetupStepState.Pending;
    public bool CanOpen => Tab is not null;
    public bool CanConfirm => CanAcknowledge && State == SetupStepState.Pending && Id != SetupStatus.Retention;
    public bool CanSkip => CanAcknowledge && !Required && State == SetupStepState.Pending;
}

/// <summary>
/// Overview (start page): setup checklist computed from the workspace (the same one the AI sees through get_setup_status),
/// the workspace profile (firm, language, retention policy), key figures and how to continue with the AI assistant.
/// </summary>
public sealed partial class OverviewViewModel : ObservableObject
{
    public const int OverviewTab = 0, SourcesTab = 1, IngestTab = 2, ReviewTab = 3, SearchTab = 4, ProfilesTab = 5, EvidenceTab = 6, ExportTab = 7, AssistantTab = 8;

    private readonly AppState _state;
    private readonly IUiDialogs _ui;

    /// <summary>Set by the shell: switches the navigation rail to a page.</summary>
    public Action<int>? Navigate { get; set; }

    public ObservableCollection<SetupStepRow> Steps { get; } = [];

    [ObservableProperty] public partial PipelineStats Stats { get; set; } = new();
    [ObservableProperty] public partial int DoneSteps { get; set; }
    [ObservableProperty] public partial int TotalSteps { get; set; }
    [ObservableProperty] public partial bool Complete { get; set; }
    [ObservableProperty] public partial string NextText { get; set; } = "";

    [ObservableProperty] public partial string FirmName { get; set; } = "";
    [ObservableProperty] public partial string FirmLanguage { get; set; } = "vi";
    [ObservableProperty] public partial bool KeepColdTier { get; set; } = true;

    public IReadOnlyList<string> Languages { get; } = ["vi", "en"];
    public double SetupPercent => TotalSteps == 0 ? 0 : 100.0 * DoneSteps / TotalSteps;
    public double AnalysedPercent => Stats.Threads == 0 ? 0 : 100.0 * Stats.ThreadsAnalyzed / Stats.Threads;

    public OverviewViewModel(AppState state, IUiDialogs ui)
    {
        _state = state;
        _ui = ui;
        state.WorkspaceChanged += Refresh;
        Refresh();
    }

    [RelayCommand]
    public void Refresh()
    {
        var repo = _state.Repo;
        var report = SetupStatus.Compute(repo);
        Steps.Clear();
        var n = 1;
        foreach (var s in report.Steps)
            Steps.Add(new SetupStepRow
            {
                Id = s.Id, Number = n++, State = s.State, Required = s.Required, CanAcknowledge = s.CanAcknowledge,
                Tab = s.Id switch
                {
                    SetupStatus.Firm or SetupStatus.Retention => null,
                    SetupStatus.Scan or SetupStatus.Analysis => IngestTab,
                    SetupStatus.SearchIndex or SetupStatus.AttachmentText or SetupStatus.Semantic => SearchTab,
                    SetupStatus.ServiceLines or SetupStatus.Insights => ProfilesTab,
                    _ => SourcesTab,
                },
            });
        DoneSteps = report.Done;
        TotalSteps = report.Total;
        Complete = report.Complete;
        NextText = report.Next is { } next ? Loc.F("Overview.Next", Loc.T("Setup.Step." + next.Id)) : Loc.T("Overview.AllDone");
        Stats = repo.GetStats();
        FirmName = WorkspaceSettings.Get(repo, WorkspaceSettings.FirmName);
        FirmLanguage = WorkspaceSettings.Get(repo, WorkspaceSettings.Language);
        KeepColdTier = !WorkspaceSettings.GetBool(repo, WorkspaceSettings.PurgeEnabled);
        OnPropertyChanged(nameof(SetupPercent));
        OnPropertyChanged(nameof(AnalysedPercent));
    }

    /// <summary>Saves the workspace profile; saving it also confirms the retention policy shown next to it.</summary>
    [RelayCommand]
    private void SaveProfile()
    {
        var repo = _state.Repo;
        try
        {
            var changes = WorkspaceSettings.Diff(repo, new Dictionary<string, string?>
            {
                [WorkspaceSettings.FirmName] = FirmName,
                [WorkspaceSettings.Language] = FirmLanguage,
                [WorkspaceSettings.PurgeEnabled] = KeepColdTier ? "false" : "true",
            });
            foreach (var c in changes)
            {
                repo.SetSetting(c.Key, c.To);
                repo.RecordAudit("settings.update", "setting", c.Key, $"{c.From} → {c.To}");
            }
            SetupStatus.Acknowledge(repo, SetupStatus.Retention, "done");
            _ui.Info("", Loc.T("Overview.Saved"));
        }
        catch (ArgumentException ex) { _ui.Error(Loc.T("Overview.ProfileTitle"), ex.Message); }
        Refresh();
    }

    [RelayCommand]
    private void Open(SetupStepRow? row)
    {
        if (row?.Tab is { } tab) Navigate?.Invoke(tab);
    }

    [RelayCommand]
    private void Confirm(SetupStepRow? row) => Acknowledge(row, "done");

    [RelayCommand]
    private void Skip(SetupStepRow? row) => Acknowledge(row, "skipped");

    private void Acknowledge(SetupStepRow? row, string state)
    {
        if (row is null) return;
        try { SetupStatus.Acknowledge(_state.Repo, row.Id, state); }
        catch (ArgumentException ex) { _ui.Error(row.Title, ex.Message); }
        Refresh();
    }

    [RelayCommand]
    private void OpenAssistant() => Navigate?.Invoke(AssistantTab);
}
