using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MaterialDesignThemes.Wpf;
using MailVault.Desktop.Services;

namespace MailVault.Desktop.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    public OverviewViewModel Overview { get; }
    public SourceRulesViewModel Rules { get; }
    public IngestViewModel Ingest { get; }
    public ReviewViewModel Review { get; }
    public SearchViewModel Search { get; }
    public ProfilesViewModel Profiles { get; }
    public EvidenceViewModel Evidence { get; }
    public ExportViewModel Export { get; }
    public SettingsViewModel Settings { get; }
    public HelpViewModel Help { get; }
    public SnackbarMessageQueue Snackbar { get; }
    /// <summary>Self-update: version button in the top bar, banner when a new version is downloaded.</summary>
    public UpdateService Updates { get; }
    private readonly IUiDialogs _ui;
    /// <summary>Background loading in progress (thin bar at the top of the content).</summary>
    public UiActivity Activity => UiActivity.Instance;

    [ObservableProperty] public partial int SelectedTab { get; set; }

    /// <summary>
    /// Navigation rail, in the order of the work: overview, the four steps (sources and scan → grouping → manual review →
    /// export and clean-up), the look-up pages, then settings. Order must match <see cref="Tabs"/>.
    /// </summary>
    public IReadOnlyList<NavItem> NavItems { get; } =
    [
        new(Loc.T("Nav.Overview"), PackIconKind.ViewDashboard, PackIconKind.ViewDashboardOutline),
        new(Loc.T("Nav.Sources"), PackIconKind.DatabaseImport, PackIconKind.DatabaseImportOutline, Loc.T("Nav.Section.Work"), 1),
        new(Loc.T("Nav.Rules"), PackIconKind.FolderAccount, PackIconKind.FolderAccountOutline, Step: 2),
        new(Loc.T("Nav.Review"), PackIconKind.ClipboardCheck, PackIconKind.ClipboardCheckOutline, Step: 3),
        new(Loc.T("Nav.Export"), PackIconKind.PackageVariantClosed, PackIconKind.PackageVariantClosed, Step: 4),
        new(Loc.T("Nav.Search"), PackIconKind.TextBoxSearch, PackIconKind.TextBoxSearchOutline, Loc.T("Nav.Section.Find")),
        new(Loc.T("Nav.Profiles"), PackIconKind.CardAccountDetails, PackIconKind.CardAccountDetailsOutline),
        new(Loc.T("Nav.Evidence"), PackIconKind.ShieldLock, PackIconKind.ShieldLockOutline),
        new(Loc.T("Nav.Settings"), PackIconKind.Cog, PackIconKind.CogOutline, ""),
    ];

    public MainViewModel(OverviewViewModel overview, SourceRulesViewModel rules, IngestViewModel ingest, ReviewViewModel review,
        SearchViewModel search, ProfilesViewModel profiles, EvidenceViewModel evidence, ExportViewModel export, SettingsViewModel settings,
        HelpViewModel help, SnackbarMessageQueue snackbar, UpdateService updates, IUiDialogs ui)
    {
        Overview = overview; Rules = rules; Ingest = ingest; Review = review; Search = search; Profiles = profiles; Evidence = evidence;
        Export = export; Settings = settings; Help = help; Snackbar = snackbar; Updates = updates; _ui = ui;
        Overview.Navigate = target =>
        {
            if (target.Section is { } section) Settings.SelectedSection = section;
            SelectedTab = target.Tab;
        };
        Settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsViewModel.SelectedSection) && SelectedTab == Tabs.Settings) RefreshAdvanced();
        };
    }

    partial void OnSelectedTabChanged(int value) => Activate(value);

    /// <summary>Loads the shown page (in the background). Called on navigation and once after the window appears.</summary>
    public void ActivateCurrent() => Activate(SelectedTab);

    private void Activate(int value)
    {
        switch (value)
        {
            case Tabs.Overview: Overview.Refresh(); break;
            case Tabs.Sources: Ingest.Refresh(); break;
            case Tabs.Rules: Rules.Refresh(); break;
            case Tabs.Review: Review.Reload(); break;
            case Tabs.Search: Search.Refresh(); break;
            case Tabs.Profiles: Profiles.Refresh(); break;
            case Tabs.Evidence: Evidence.Refresh(); break;
            case Tabs.Export: Export.Refresh(); break;
            case Tabs.Settings: Settings.Refresh(); Settings.ServiceLines.Refresh(); Settings.Assistant.RefreshCommand.Execute(null); RefreshAdvanced(); break;
        }
    }

    /// <summary>Settings → Advanced shows the search index, attachments and meaning index: counted only when it is open.</summary>
    private void RefreshAdvanced()
    {
        if (Settings.SelectedSection == SettingsViewModel.AdvancedSection) Search.Refresh();
    }

    /// <summary>Ctrl+1…9 keyboard shortcuts for the pages.</summary>
    [RelayCommand]
    private void SelectTab(string index) => SelectedTab = int.Parse(index, System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The "?" in the top bar: list of all help topics.</summary>
    [RelayCommand]
    private void OpenHelp() => Help.ShowIndexCommand.Execute(null);

    /// <summary>Version button: a downloaded version restarts into it; otherwise Settings → General shows the update options.</summary>
    [RelayCommand]
    private void VersionClick()
    {
        if (Updates.State == VersionState.Ready)
        {
            RestartToUpdate();
            return;
        }
        Settings.SelectedSection = SettingsViewModel.GeneralSection;
        SelectedTab = Tabs.Settings;
        if (Updates.IsInstalled) Updates.CheckNowCommand.Execute(null);
    }

    /// <summary>
    /// Closes the app so the downloaded version is installed, then reopens it. Not while the Mail Vault MCP server runs from the
    /// install folder (Claude Desktop / Claude Code must be closed first); work in progress is confirmed first.
    /// </summary>
    [RelayCommand]
    private void RestartToUpdate()
    {
        if (Updates.ReadyVersion is not { } version) return;
        if (UpdateService.McpServerRunning())
        {
            _ui.Info(Loc.T("Update.Title"), Loc.T("Update.McpRunning"));
            return;
        }
        var busy = Ingest.IsBusy || Export.IsBusy;
        if (busy && !_ui.Confirm(Loc.T("Update.Title"), Loc.F("Update.RestartBody", version) + "\n\n" + Loc.T("Shell.RestartBusy"))) return;
        Updates.RequestRestart();
        App.ExitForUpdate();
    }
}

/// <summary>
/// A navigation-rail destination: filled icon when selected, outlined otherwise. <paramref name="Section"/> (non-null) draws a
/// divider above the item, with a small caption when not empty; <paramref name="Step"/> numbers the workflow steps.
/// </summary>
public sealed record NavItem(string Title, PackIconKind SelectedIcon, PackIconKind UnselectedIcon, string? Section = null, int? Step = null)
{
    public bool HasSection => Section is not null;
    public bool HasSectionCaption => !string.IsNullOrEmpty(Section);
    public bool HasStep => Step is not null;
}

public static class AppInfo
{
    public static string Version { get; } =
        System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(
            typeof(AppInfo).Assembly)?.InformationalVersion ?? "0.0.0";
}
