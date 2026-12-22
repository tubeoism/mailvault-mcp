using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using MaterialDesignThemes.Wpf;
using Microsoft.Win32;

namespace MailVault.Desktop.Services;

public enum ThemeMode { System, Light, Dark }

/// <summary>
/// Light / dark / follow-Windows theme, applied instantly (no restart). The MaterialDesign base theme is switched and the
/// blue palette of that mode (<c>Resources/Palette.{Light|Dark}.xaml</c>) is merged last, so its brushes win over the
/// generated ones: every text/background pair there is chosen for WCAG AA contrast. The Windows title bar of every window
/// (dialogs included) follows the mode too, so a dark window never sits under a light title bar.
/// </summary>
public sealed class ThemeService : IDisposable
{
    public ThemeMode Mode { get; private set; } = ThemeMode.System;
    public bool IsDark { get; private set; }
    public event Action? Changed;

    public ThemeService()
    {
        SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;
        RegisterTitleBarHandler();
    }

    private static bool _titleBarHandler;

    /// <summary>Every window that appears later gets the title bar of the current mode (registered once per process).</summary>
    private void RegisterTitleBarHandler()
    {
        if (_titleBarHandler) return;
        _titleBarHandler = true;
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) => ApplyTitleBar((Window)sender, IsDark)));
    }

    public void Apply(ThemeMode mode)
    {
        Mode = mode;
        IsDark = mode == ThemeMode.Dark || (mode == ThemeMode.System && IsWindowsDark());
        var baseTheme = IsDark ? BaseTheme.Dark : BaseTheme.Light;
        var dicts = Application.Current?.Resources.MergedDictionaries;
        if (dicts?.OfType<CustomColorTheme>().FirstOrDefault() is { } custom)
        {
            custom.BaseTheme = baseTheme;
            custom.PrimaryColor = (Color)ColorConverter.ConvertFromString(IsDark ? "#A8C7FA" : "#0B57D0");
            custom.SecondaryColor = (Color)ColorConverter.ConvertFromString(IsDark ? "#93CCFF" : "#00639B");
        }
        else if (dicts?.OfType<BundledTheme>().FirstOrDefault() is { } bundled)
        {
            bundled.BaseTheme = baseTheme;
        }
        else
        {
            var palette = new PaletteHelper();
            var theme = palette.GetTheme();
            theme.SetBaseTheme(IsDark ? BaseTheme.Dark : BaseTheme.Light);
            palette.SetTheme(theme);
        }
        if (dicts is not null) ApplyPalette(dicts);
        if (Application.Current is { } app)
            foreach (Window w in app.Windows) ApplyTitleBar(w, IsDark);
        Changed?.Invoke();
    }

    private ResourceDictionary? _palette;

    private void ApplyPalette(System.Collections.ObjectModel.Collection<ResourceDictionary> dicts)
    {
        var palette = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/mailvault;component/Resources/Palette.{(IsDark ? "Dark" : "Light")}.xaml", UriKind.Absolute),
        };
        if (_palette is not null) dicts.Remove(_palette);
        dicts.Add(palette);
        _palette = palette;
        ScoreBrushes.Apply(palette);
    }

    public ThemeMode Next() => Mode switch
    {
        ThemeMode.System => ThemeMode.Light,
        ThemeMode.Light => ThemeMode.Dark,
        _ => ThemeMode.System,
    };

    internal void OnSystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        // Windows reports the light/dark app setting under General on some builds and under Color on others.
        if (Mode != ThemeMode.System || e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.Color)) return;
        // Raised by Windows for many unrelated changes (wallpaper, unlock, display): a failure here must never reach the user.
        // Queued, never waited for: Windows' event thread (and, when this service was created on another UI thread, that thread)
        // would stand still until the application's dispatcher answers — for ever when it is not running.
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            try { Apply(ThemeMode.System); }
            catch (Exception ex) { App.LogError("theme", ex); }
        });
    }

    internal static bool IsWindowsDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch (System.Security.SecurityException) { return false; }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>DWMWA_USE_IMMERSIVE_DARK_MODE (Windows 10 20H1 and later); older builds ignore it.</summary>
    private const int DwmUseImmersiveDarkMode = 20;

    /// <summary>Dark or light Windows title bar for one window. A window without a handle yet is done when it loads.</summary>
    internal static void ApplyTitleBar(Window window, bool dark)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            var on = dark ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DwmUseImmersiveDarkMode, ref on, sizeof(int));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Not available on this Windows build: the title bar keeps the system colours.
        }
    }

    public void Dispose() => SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
}

/// <summary>
/// Score badge fills (5/4 high, 3 mid, 2/1 low, none). The brush objects stay the same and only their colour changes with
/// the theme, so badges already on screen follow a light/dark switch. Text on them uses <see cref="Foreground"/>.
/// </summary>
public static class ScoreBrushes
{
    public static SolidColorBrush High { get; } = new();
    public static SolidColorBrush Mid { get; } = new();
    public static SolidColorBrush Low { get; } = new();
    public static SolidColorBrush None { get; } = new();

    /// <summary>Copies the score colours of the active palette (<c>App.Brush.Score.*</c>).</summary>
    public static void Apply(ResourceDictionary palette)
    {
        Set(High, palette, "High");
        Set(Mid, palette, "Mid");
        Set(Low, palette, "Low");
        Set(None, palette, "None");
    }

    private static void Set(SolidColorBrush target, ResourceDictionary palette, string name)
    {
        // A brush WPF froze (e.g. used as a StaticResource inside a template) cannot change colour: keep the old one rather
        // than fail. Text on badges uses the palette brush App.Brush.Score.Foreground through DynamicResource.
        if (target.IsFrozen) return;
        if (palette["App.Brush.Score." + name] is SolidColorBrush b) target.Color = b.Color;
    }
}
