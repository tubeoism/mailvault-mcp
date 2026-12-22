using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailVault.Core;
using MailVault.Core.Setup;
using MailVault.Desktop.Services;

namespace MailVault.Desktop.ViewModels;

/// <summary>One level of the 1–5 keep score, with what it means and whether it is kept at the current threshold.</summary>
public sealed partial class KeepLevelRow : ObservableObject
{
    public required int Score { get; init; }
    public string Title => Loc.T($"Keep.Level{Score}.Title");
    public string Description => Loc.T($"Keep.Level{Score}.Desc");
    [ObservableProperty, NotifyPropertyChangedFor(nameof(OutcomeText))] public partial bool IsKept { get; set; }
    public string OutcomeText => Loc.T(IsKept ? "Keep.Outcome.Keep" : "Keep.Outcome.Delete");

    /// <summary>The owner's own wording of this level for the AI (empty = built-in criteria).</summary>
    [ObservableProperty] public partial string Custom { get; set; } = "";
}

/// <summary>One retention rule as shown in the settings.</summary>
public sealed record RetentionRuleRow(long Id, string ActionText, bool IsKeep, string KindText, string Value, string? Note)
{
    public string Text => string.IsNullOrEmpty(Value) ? KindText : $"{KindText}: {Value}";
}

public sealed record RuleChoice(string Value, string Label);

public sealed record ThemeOption(ThemeMode Value, string Label);
public sealed record LanguageOption(string Value, string Label);

/// <summary>
/// Settings, in one place: general (working folder, firm, languages, theme), keeping emails (keep level and what happens to
/// emails that are not kept), connecting the AI tools, and advanced (search index, attachments, search by meaning).
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    public const int GeneralSection = 0, KeepSection = 1, ServiceLinesSection = 2, AiSection = 3, AdvancedSection = 4;

    private readonly AppState _state;
    private readonly IUiDialogs _ui;
    private readonly ThemeService _theme;
    private readonly IngestViewModel _ingest;
    private readonly ExportViewModel _export;
    private readonly IStartupRegistration _startup;
    private bool _loading;

    public AssistantViewModel Assistant { get; }
    public SearchViewModel Search { get; }
    /// <summary>Settings → Service lines (moved here from the Profiles page).</summary>
    public ServiceLinesViewModel ServiceLines { get; }
    /// <summary>Settings → General → Updates (channel, what to do with new versions, check now).</summary>
    public UpdateService Updates { get; }

    [ObservableProperty] public partial int SelectedSection { get; set; }

    // ------------------------------------------------------------------ general
    [ObservableProperty] public partial string WorkspaceFolder { get; set; } = "";
    [ObservableProperty] public partial string FirmName { get; set; } = "";
    [ObservableProperty] public partial LanguageOption? AiLanguage { get; set; }
    [ObservableProperty] public partial LanguageOption? UiLanguage { get; set; }
    [ObservableProperty] public partial ThemeOption? Theme { get; set; }

    public IReadOnlyList<LanguageOption> Languages { get; } =
        [new("vi", Loc.T("Lang.Vietnamese")), new("en", Loc.T("Lang.English"))];

    public IReadOnlyList<ThemeOption> Themes { get; } =
        [new(ThemeMode.System, Loc.T("Theme.System")), new(ThemeMode.Light, Loc.T("Theme.Light")), new(ThemeMode.Dark, Loc.T("Theme.Dark"))];

    // ------------------------------------------------------------------ keeping emails
    [ObservableProperty] public partial int Threshold { get; set; } = 3;
    [ObservableProperty] public partial bool KeepColdTier { get; set; } = true;
    /// <summary>Holding a whole thread takes only its KEEP (or undecided) emails; false = every email (default).</summary>
    [ObservableProperty] public partial bool HoldKeepOnly { get; set; }
    /// <summary>Scoring also writes the thread insight (one AI read instead of two).</summary>
    [ObservableProperty] public partial bool CombineInsights { get; set; } = true;

    partial void OnHoldKeepOnlyChanged(bool value)
    {
        if (!_loading) KeepDirty = true;
    }

    partial void OnCombineInsightsChanged(bool value)
    {
        if (!_loading) KeepDirty = true;
    }
    [ObservableProperty] public partial bool KeepDirty { get; set; }
    public IReadOnlyList<KeepLevelRow> Levels { get; } = [.. Enumerable.Range(1, 5).Reverse().Select(i => new KeepLevelRow { Score = i })];
    public string ThresholdSummary => Loc.F("Keep.Summary", Threshold);

    // criteria for the AI and the owner's own rules
    [ObservableProperty] public partial string ExtraCriteria { get; set; } = "";
    public System.Collections.ObjectModel.ObservableCollection<RetentionRuleRow> Rules { get; } = [];
    public IReadOnlyList<RuleChoice> RuleActions { get; } = [new("KEEP", Loc.T("Rules2.Action.KEEP")), new("DELETE", Loc.T("Rules2.Action.DELETE"))];
    public IReadOnlyList<RuleChoice> RuleKinds { get; } =
        [.. Core.Analysis.RetentionRules.Kinds.Select(k => new RuleChoice(k, Loc.T("Rules2.Kind." + k)))];
    [ObservableProperty] public partial RuleChoice? NewRuleAction { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NewRuleHint))] public partial RuleChoice? NewRuleKind { get; set; }
    [ObservableProperty] public partial string NewRuleValue { get; set; } = "";
    [ObservableProperty] public partial string NewRuleNote { get; set; } = "";
    public string NewRuleHint => Loc.T("Rules2.Hint." + (NewRuleKind?.Value ?? "group"));

    public SettingsViewModel(AppState state, IUiDialogs ui, ThemeService theme, AssistantViewModel assistant, SearchViewModel search,
        IngestViewModel ingest, ExportViewModel export, ServiceLinesViewModel serviceLines, UpdateService updates,
        IStartupRegistration startup)
    {
        _startup = startup;
        Updates = updates;
        _state = state;
        _ui = ui;
        _theme = theme;
        _ingest = ingest;
        _export = export;
        Assistant = assistant;
        Search = search;
        ServiceLines = serviceLines;
        foreach (var l in Levels)
            l.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(KeepLevelRow.Custom) && !_loading) KeepDirty = true;
            };
        state.WorkspaceChanged += Refresh;
    }

    private readonly BackgroundLoader _loader = new();

    private sealed record SettingsData(string FirmName, string AiLanguage, string? Threshold, bool PurgeEnabled,
        IReadOnlyDictionary<int, string?> Levels, string? Extra, IReadOnlyList<Core.Analysis.RetentionRule> Rules,
        bool HoldKeepOnly, bool CombineInsights);

    /// <summary>Reads the settings in the background (the page stays usable while the database is busy).</summary>
    public void Refresh() => UiTask.Forget(RefreshAsync());

    public Task RefreshAsync()
    {
        var repo = _state.Repo;
        var scores = Levels.Select(l => l.Score).ToList();
        return _loader.RunAsync("Settings.Refresh", () =>
        {
            var s = WorkspaceSettings.Read(repo, [WorkspaceSettings.FirmName, WorkspaceSettings.Language, WorkspaceSettings.Threshold, WorkspaceSettings.PurgeEnabled,
                WorkspaceSettings.RubricExtra, WorkspaceSettings.HoldThreadScope, WorkspaceSettings.CombineInsights, .. scores.Select(WorkspaceSettings.RubricLevel)]);
            return new SettingsData(s.Get(WorkspaceSettings.FirmName), s.Get(WorkspaceSettings.Language), s.Stored(WorkspaceSettings.Threshold),
                s.GetBool(WorkspaceSettings.PurgeEnabled), scores.ToDictionary(x => x, x => s.Stored(WorkspaceSettings.RubricLevel(x))),
                s.Stored(WorkspaceSettings.RubricExtra), Core.Analysis.RetentionRules.List(repo).ToList(),
                s.Get(WorkspaceSettings.HoldThreadScope) == "keep", s.GetBool(WorkspaceSettings.CombineInsights));
        }, Apply);
    }

    private void Apply(SettingsData d)
    {
        _loading = true;
        WorkspaceFolder = _state.Workspace.Root;
        FirmName = d.FirmName;
        AiLanguage = Languages.FirstOrDefault(l => l.Value == d.AiLanguage) ?? Languages[0];
        UiLanguage = Languages.FirstOrDefault(l => l.Value == Loc.Language) ?? Languages[0];
        Theme = Themes.FirstOrDefault(t => t.Value == _theme.Mode) ?? Themes[0];
        Threshold = int.TryParse(d.Threshold, out var t) && t is >= 1 and <= 5 ? t : 3;
        KeepColdTier = !d.PurgeEnabled;
        HoldKeepOnly = d.HoldKeepOnly;
        CombineInsights = d.CombineInsights;
        foreach (var l in Levels) l.Custom = d.Levels.GetValueOrDefault(l.Score) ?? "";
        ExtraCriteria = d.Extra ?? "";
        NewRuleAction ??= RuleActions[0];
        NewRuleKind ??= RuleKinds[0];
        ShowRules(d.Rules);
        UpdateLevels();
        KeepDirty = false;
        _loading = false;
    }

    private void UpdateLevels()
    {
        foreach (var l in Levels) l.IsKept = l.Score >= Threshold;
        OnPropertyChanged(nameof(ThresholdSummary));
    }

    partial void OnThresholdChanged(int value)
    {
        UpdateLevels();
        if (!_loading) KeepDirty = true;
    }

    partial void OnKeepColdTierChanged(bool value)
    {
        if (!_loading) KeepDirty = true;
    }

    partial void OnExtraCriteriaChanged(string value)
    {
        if (!_loading) KeepDirty = true;
    }

    private async Task LoadRulesAsync()
    {
        var repo = _state.Repo;
        ShowRules(await UiTask.ReadAsync("Settings.LoadRules", () => Core.Analysis.RetentionRules.List(repo).ToList()));
    }

    private void ShowRules(IEnumerable<Core.Analysis.RetentionRule> rules)
    {
        Rules.Clear();
        foreach (var r in rules)
        {
            var keep = r.Action == Core.Domain.Disposition.Keep;
            var value = r.Kind == "group" ? Loc.T("Group." + r.Value switch { "CLIENT" => "Client", "PROJECT" => "Project", _ => "Internal" }) : r.Value;
            Rules.Add(new RetentionRuleRow(r.Id, Loc.T("Rules2.Action." + (keep ? "KEEP" : "DELETE")), keep, Loc.T("Rules2.Kind." + r.Kind), value, r.Note));
        }
    }

    /// <summary>Adds a rule; it is applied at once to every scored email.</summary>
    [RelayCommand]
    private async Task AddRule()
    {
        if (NewRuleAction is null || NewRuleKind is null) return;
        var ops = new Core.Agent.WorkspaceOperations(_state.Repo, _state.Workspace);
        var (action, kind, value, note) = (NewRuleAction.Value, NewRuleKind.Value, NewRuleValue, NewRuleNote);
        try
        {
            if (!await UiTask.TryWriteAsync(_ui, Loc.T("Rules2.Title"), _state.Workspace, "Settings.AddRule",
                    () => ops.SetRetentionRule(action, kind, value, note))) return;
        }
        catch (ArgumentException ex)
        {
            _ui.Error(Loc.T("Rules2.Title"), ex.Message);
            return;
        }
        NewRuleValue = "";
        NewRuleNote = "";
        await LoadRulesAsync();
        _ui.Info("", Loc.T("Rules2.Added"));
    }

    [RelayCommand]
    private async Task RemoveRule(RetentionRuleRow? row)
    {
        if (row is null || !_ui.Confirm(Loc.T("Rules2.Title"), Loc.F("Rules2.RemoveConfirm", row.Text))) return;
        var repo = _state.Repo;
        if (!await UiTask.TryWriteAsync(_ui, Loc.T("Rules2.Title"), _state.Workspace, "Settings.RemoveRule",
                () => Core.Analysis.RetentionRules.Remove(repo, row.Id))) return;
        await LoadRulesAsync();
    }

    /// <summary>Back to the built-in criteria for the AI.</summary>
    [RelayCommand]
    private void ResetCriteria()
    {
        foreach (var l in Levels) l.Custom = "";
        ExtraCriteria = "";
        KeepDirty = true;
    }

    /// <summary>Start Mail Vault when Windows starts (per-user Run entry, opens in the notification area).</summary>
    public bool StartWithWindows
    {
        get => _startup.IsEnabled();
        set
        {
            try { _startup.Set(value); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException)
            {
                _ui.Error(Loc.T("Settings.Title"), ex.Message);
            }
            // Starting hidden needs the tray icon to come back.
            if (value && !MinimizeToTray) MinimizeToTray = true;
            OnPropertyChanged();
        }
    }

    /// <summary>Closing or minimising the window keeps the app running in the notification area.</summary>
    public bool MinimizeToTray
    {
        get => _state.Settings.MinimizeToTray;
        set
        {
            if (_state.Settings.MinimizeToTray == value) return;
            _state.Settings.MinimizeToTray = value;
            _state.Settings.Save();
            App.ApplyBackgroundMode();
            OnPropertyChanged();
        }
    }

    /// <summary>The theme applies at once.</summary>
    partial void OnThemeChanged(ThemeOption? value)
    {
        if (_loading || value is null || value.Value == _theme.Mode) return;
        _theme.Apply(value.Value);
        _state.Settings.Theme = value.Value;
        _state.Settings.Save();
    }

    /// <summary>The interface language needs a restart (every view is rebuilt).</summary>
    partial void OnUiLanguageChanged(LanguageOption? value)
    {
        if (_loading || value is null || value.Value == Loc.Language) return;
        var busy = _ingest.IsBusy || _export.IsBusy;
        var msg = Loc.F("Shell.RestartBody", value.Label) + (busy ? "\n\n" + Loc.T("Shell.RestartBusy") : "");
        if (!_ui.Confirm(Loc.T("Shell.RestartTitle"), msg))
        {
            _loading = true;
            UiLanguage = Languages.FirstOrDefault(l => l.Value == Loc.Language);
            _loading = false;
            return;
        }
        _state.Settings.Language = value.Value;
        _state.Settings.Save();
        App.Restart();
    }

    /// <summary>Firm name and the language the AI writes summaries and profiles in.</summary>
    [RelayCommand]
    private async Task SaveGeneral()
    {
        var repo = _state.Repo;
        var values = new Dictionary<string, string?>
        {
            [WorkspaceSettings.FirmName] = FirmName,
            [WorkspaceSettings.Language] = AiLanguage?.Value ?? "vi",
        };
        try
        {
            if (!await UiTask.TryWriteAsync(_ui, Loc.T("Settings.Title"), _state.Workspace, "Settings.SaveGeneral", () => SaveSettings(repo, values))) return;
        }
        catch (ArgumentException ex) { _ui.Error(Loc.T("Settings.Title"), ex.Message); return; }
        _ui.Info("", Loc.T("Settings.Saved"));
    }

    /// <summary>
    /// Saves the keep level (re-applied to every scored email) and the policy for emails that are not kept. Re-applying
    /// the level rewrites every assessment, so it runs in the background.
    /// </summary>
    [RelayCommand]
    private async Task SaveKeep()
    {
        var repo = _state.Repo;
        var values = new Dictionary<string, string?>
        {
            [WorkspaceSettings.PurgeEnabled] = KeepColdTier ? "false" : "true",
            [WorkspaceSettings.RubricExtra] = ExtraCriteria,
            [WorkspaceSettings.HoldThreadScope] = HoldKeepOnly ? "keep" : "all",
            [WorkspaceSettings.CombineInsights] = CombineInsights ? "true" : "false",
        };
        foreach (var l in Levels) values[WorkspaceSettings.RubricLevel(l.Score)] = l.Custom;
        var value = Math.Clamp(Threshold, 1, 5);
        var askRescore = false;
        try
        {
            if (!await UiTask.TryWriteAsync(_ui, Loc.T("Settings.Title"), _state.Workspace, "Settings.SaveKeep", () =>
                {
                    var before = Core.Analysis.AnalysisPrompt.EffectiveVersion(Core.Analysis.AnalysisRubric.Load(repo));
                    SaveSettings(repo, values);   // validated first: nothing (not even the keep level) changes on an error
                    var text = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    if (repo.GetSetting("ai.threshold") != text) repo.SetThreshold(value);
                    var criteriaChanged = before != Core.Analysis.AnalysisPrompt.EffectiveVersion(Core.Analysis.AnalysisRubric.Load(repo));
                    SetupStatus.Acknowledge(repo, SetupStatus.Threshold, "done");
                    SetupStatus.Acknowledge(repo, SetupStatus.Retention, "done");
                    askRescore = criteriaChanged && repo.GetStats().ThreadsAnalyzed > 0;
                })) return;
        }
        catch (ArgumentException ex) { _ui.Error(Loc.T("Settings.Title"), ex.Message); return; }
        KeepDirty = false;
        _ui.Info("", Loc.T("Settings.Saved"));
        if (askRescore && _ui.Confirm(Loc.T("Criteria.Title"), Loc.T("Criteria.Rescore")))
        {
            var ops = new Core.Agent.WorkspaceOperations(repo, _state.Workspace);
            var n = 0;
            if (await UiTask.TryWriteAsync(_ui, Loc.T("Criteria.Title"), _state.Workspace, "Settings.Requeue", () => n = ops.RequeueOtherCriteria()))
                _ui.Info("", Loc.F("Criteria.Requeued", n));
        }
    }

    /// <summary>Validates and stores settings (audited); throws <see cref="ArgumentException"/> before writing anything invalid.</summary>
    private static void SaveSettings(Core.Data.Repository repo, Dictionary<string, string?> values)
    {
        foreach (var c in WorkspaceSettings.Diff(repo, values))
        {
            repo.SetSetting(c.Key, c.To);
            repo.RecordAudit("settings.update", "setting", c.Key, $"{c.From} → {c.To}");
        }
    }

    /// <summary>
    /// Switch to another working folder: move or copy the data there (verified copy), or just open it. The MCP entries of
    /// the AI tools are then pointed at the new folder.
    /// </summary>
    [RelayCommand]
    private async Task ChangeWorkspace()
    {
        if (_ui.PickFolder(Loc.T("Src.PickWorkspace"), WorkspaceFolder) is not { } f) return;
        var state = _state;
        var (protectedFolders, sourcePaths) = await UiTask.ReadAsync("Settings.SourcePaths",
            () => (state.ProtectedSourceFolders, Core.Sources.SourceList.AllPaths(state.Repo)));
        var dialog = new Views.WorkspaceMoveWindow(_state.Workspace, f, protectedFolders, sourcePaths)
        {
            Owner = System.Windows.Application.Current?.MainWindow,
        };
        dialog.ShowDialog();
        if (!dialog.Completed) return;
        try
        {
            // Opening may upgrade the schema (backup + migration) of a large database: off the UI thread. The pages
            // reload once it is open (WorkspaceChanged is raised back on the UI thread).
            await Task.Run(() => state.Open(f, raiseChanged: false));
            _state.RaiseWorkspaceChanged();
            _state.Settings.Save();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            _ui.Error(Loc.T("Src.Workspace"), ex.Message);
            return;
        }
        var updated = Assistant.UpdateInstalledEntries();
        var folder = _state.Workspace.Root;
        var message = dialog.Mode switch
        {
            WorkspaceMoveMode.Move when dialog.Result?.OldFolderKept == true => Loc.F("Move.DoneOldKept", folder),
            WorkspaceMoveMode.Move => Loc.F("Move.DoneMoved", folder),
            WorkspaceMoveMode.Copy => Loc.F("Move.DoneCopied", folder),
            _ => Loc.F("Src.WorkspaceOpened", folder),
        };
        if (updated.Count > 0) message += " " + Loc.F("Move.McpUpdated", string.Join(", ", updated));
        _ui.Info("", message);
    }

    [RelayCommand]
    private void OpenWorkspace() => _ui.OpenPath(WorkspaceFolder);
}
