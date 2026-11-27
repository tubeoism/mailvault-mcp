using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MaterialDesignThemes.Wpf;
using MailVault.Desktop.Services;

namespace MailVault.Desktop.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly AppSettings _settings;
    private readonly ThemeService _theme;
    private readonly IUiDialogs _ui;

    public OverviewViewModel Overview { get; }
    public SourceRulesViewModel Sources { get; }
    public IngestViewModel Ingest { get; }
    public ReviewViewModel Review { get; }
    public SearchViewModel Search { get; }
    public ProfilesViewModel Profiles { get; }
    public EvidenceViewModel Evidence { get; }
    public ExportViewModel Export { get; }
    public AssistantViewModel Assistant { get; }
    public SnackbarMessageQueue Snackbar { get; }

    [ObservableProperty] public partial int SelectedTab { get; set; }

    /// <summary>Informational version stamped at build time, e.g. "v0.1.0" or "v0.1.0-dev.3+a1b2c3d".</summary>
    public string AppVersion { get; } = "v" + AppInfo.Version;

    /// <summary>M3 navigation-rail destinations: filled icon when selected, outlined otherwise.</summary>
    public IReadOnlyList<NavItem> NavItems { get; } =
    [
        new(Loc.T("Nav.Overview"), PackIconKind.ViewDashboard, PackIconKind.ViewDashboardOutline),
        new(Loc.T("Nav.Step1"), PackIconKind.FolderCog, PackIconKind.FolderCogOutline),
        new(Loc.T("Nav.Step2"), PackIconKind.DatabaseSearch, PackIconKind.DatabaseSearchOutline),
        new(Loc.T("Nav.Step3"), PackIconKind.ClipboardCheck, PackIconKind.ClipboardCheckOutline),
        new(Loc.T("Nav.Search"), PackIconKind.TextBoxSearch, PackIconKind.TextBoxSearchOutline),
        new(Loc.T("Nav.Profiles"), PackIconKind.CardAccountDetails, PackIconKind.CardAccountDetailsOutline),
        new(Loc.T("Nav.Evidence"), PackIconKind.ShieldLock, PackIconKind.ShieldLockOutline),
        new(Loc.T("Nav.Step4"), PackIconKind.PackageVariantClosed, PackIconKind.PackageVariantClosed),
        new(Loc.T("Nav.Assistant"), PackIconKind.RobotHappy, PackIconKind.RobotHappyOutline),
    ];

    public MainViewModel(OverviewViewModel overview, SourceRulesViewModel sources, IngestViewModel ingest, ReviewViewModel review,
        SearchViewModel search, ProfilesViewModel profiles, EvidenceViewModel evidence, ExportViewModel export, AssistantViewModel assistant, AppSettings settings, ThemeService theme, IUiDialogs ui, SnackbarMessageQueue snackbar)
    {
        Overview = overview; Sources = sources; Ingest = ingest; Review = review; Search = search; Profiles = profiles; Evidence = evidence; Export = export; Assistant = assistant;
        Overview.Navigate = tab => SelectedTab = tab;
        _settings = settings; _theme = theme; _ui = ui; Snackbar = snackbar;
        _theme.Changed += () => { OnPropertyChanged(nameof(ThemeIcon)); OnPropertyChanged(nameof(ThemeTooltip)); };
    }

    partial void OnSelectedTabChanged(int value)
    {
        switch (value)
        {
            case OverviewViewModel.OverviewTab: Overview.Refresh(); break;
            case OverviewViewModel.IngestTab: Ingest.Refresh(); break;
            case OverviewViewModel.ReviewTab: Review.Reload(); break;
            case OverviewViewModel.SearchTab: Search.Refresh(); break;
            case OverviewViewModel.ProfilesTab: Profiles.Refresh(); break;
            case OverviewViewModel.EvidenceTab: Evidence.Refresh(); break;
            case OverviewViewModel.ExportTab: Export.Refresh(); break;
            case OverviewViewModel.AssistantTab: Assistant.RefreshCommand.Execute(null); break;
        }
    }

    /// <summary>Ctrl+1…9 keyboard shortcuts for the pages.</summary>
    [RelayCommand]
    private void SelectTab(string index) => SelectedTab = int.Parse(index, System.Globalization.CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ theme
    public PackIconKind ThemeIcon => _theme.Mode switch
    {
        ThemeMode.Light => PackIconKind.WhiteBalanceSunny,
        ThemeMode.Dark => PackIconKind.WeatherNight,
        _ => PackIconKind.ThemeLightDark,
    };

    public string ThemeTooltip => Loc.F("Shell.ThemeTooltip", Loc.T("Theme." + _theme.Mode));

    [RelayCommand]
    private void ToggleTheme()
    {
        var next = _theme.Next();
        _theme.Apply(next);
        _settings.Theme = next;
        _settings.Save();
        _ui.Info("", Loc.F("Shell.ThemeChanged", Loc.T("Theme." + next)));
    }

    // ------------------------------------------------------------------ language (restart)
    public string LanguageLabel => Loc.Language == "vi" ? "VI" : "EN";
    public string OtherLanguageName => Loc.T(Loc.Language == "vi" ? "Lang.English" : "Lang.Vietnamese");

    [RelayCommand]
    private void ToggleLanguage()
    {
        var next = Loc.Language == "vi" ? "en" : "vi";
        var busy = Ingest.IsBusy || Export.IsBusy;
        var msg = Loc.F("Shell.RestartBody", OtherLanguageName) + (busy ? "\n\n" + Loc.T("Shell.RestartBusy") : "");
        if (!_ui.Confirm(Loc.T("Shell.RestartTitle"), msg)) return;
        _settings.Language = next;
        _settings.Save();
        App.Restart();
    }
}

/// <summary>Item shape expected by MaterialDesign3.NavigationRail*ListBoxItem (binds SelectedIcon / UnselectedIcon).</summary>
public sealed record NavItem(string Title, PackIconKind SelectedIcon, PackIconKind UnselectedIcon);

public static class AppInfo
{
    public static string Version { get; } =
        System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(
            typeof(AppInfo).Assembly)?.InformationalVersion ?? "0.0.0";
}
