using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MaterialDesignThemes.Wpf;
using PstDistill.Desktop.Services;

namespace PstDistill.Desktop.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly AppSettings _settings;
    private readonly ThemeService _theme;
    private readonly IUiDialogs _ui;

    public SourceRulesViewModel Sources { get; }
    public IngestViewModel Ingest { get; }
    public ReviewViewModel Review { get; }
    public ExportViewModel Export { get; }
    public SnackbarMessageQueue Snackbar { get; }

    [ObservableProperty] public partial int SelectedTab { get; set; }

    public MainViewModel(SourceRulesViewModel sources, IngestViewModel ingest, ReviewViewModel review, ExportViewModel export,
        AppSettings settings, ThemeService theme, IUiDialogs ui, SnackbarMessageQueue snackbar)
    {
        Sources = sources; Ingest = ingest; Review = review; Export = export;
        _settings = settings; _theme = theme; _ui = ui; Snackbar = snackbar;
        _theme.Changed += () => { OnPropertyChanged(nameof(ThemeIcon)); OnPropertyChanged(nameof(ThemeTooltip)); };
    }

    partial void OnSelectedTabChanged(int value)
    {
        switch (value)
        {
            case 1: Ingest.Refresh(); break;
            case 2: Review.Reload(); break;
            case 3: Export.Refresh(); break;
        }
    }

    /// <summary>Ctrl+1…4 keyboard shortcuts for the four steps.</summary>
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
