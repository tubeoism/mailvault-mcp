using System.Windows;
using MaterialDesignThemes.Wpf;
using Microsoft.Win32;

namespace MailVault.Desktop.Services;

public enum ThemeMode { System, Light, Dark }

/// <summary>
/// Light / dark / follow-Windows theme for MaterialDesignInXaml, applied instantly (no restart).
/// Switches the app's Material Design 3 <see cref="CustomColorTheme"/>; its ColorAdjustment keeps primary colours readable on dark surfaces.
/// </summary>
public sealed class ThemeService : IDisposable
{
    public ThemeMode Mode { get; private set; } = ThemeMode.System;
    public bool IsDark { get; private set; }
    public event Action? Changed;

    public ThemeService() => SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;

    public void Apply(ThemeMode mode)
    {
        Mode = mode;
        IsDark = mode == ThemeMode.Dark || (mode == ThemeMode.System && IsWindowsDark());
        var baseTheme = IsDark ? BaseTheme.Dark : BaseTheme.Light;
        var dicts = Application.Current?.Resources.MergedDictionaries;
        if (dicts?.OfType<CustomColorTheme>().FirstOrDefault() is { } custom)
        {
            custom.BaseTheme = baseTheme;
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
        Changed?.Invoke();
    }

    public ThemeMode Next() => Mode switch
    {
        ThemeMode.System => ThemeMode.Light,
        ThemeMode.Light => ThemeMode.Dark,
        _ => ThemeMode.System,
    };

    private void OnSystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (Mode == ThemeMode.System && e.Category == UserPreferenceCategory.General)
            Application.Current?.Dispatcher.Invoke(() => Apply(ThemeMode.System));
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

    public void Dispose() => SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
}
