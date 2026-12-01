using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using H.NotifyIcon;
using Microsoft.Win32;

namespace MailVault.Desktop.Services;

/// <summary>
/// "Start with Windows" (a per-user Run entry, started with <c>--minimized</c>) and "keep running in the notification area"
/// (closing or minimising hides the window; the tray menu opens it again or exits).
/// </summary>
public static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ValueName = "Mail Vault MCP";
    public const string MinimizedArg = "--minimized";

    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) is string;
    }

    /// <summary>Adds or removes the Run entry for the current user (no admin rights needed).</summary>
    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled && Environment.ProcessPath is { } exe) key.SetValue(ValueName, $"\"{exe}\" {MinimizedArg}");
        else if (key.GetValue(ValueName) is not null) key.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}

/// <summary>One running copy per user: a second start brings the first window back and exits.</summary>
public sealed class SingleInstance : IDisposable
{
    private const string MutexName = @"Local\MailVault.Desktop";
    private const string SignalName = @"Local\MailVault.Desktop.Show";
    private Mutex? _mutex;
    private EventWaitHandle? _signal;
    private RegisteredWaitHandle? _wait;

    /// <summary>True when this is the first copy; otherwise the first copy has been asked to show itself.</summary>
    public bool TryClaim()
    {
        _mutex = new Mutex(true, MutexName, out var first);
        _signal = new EventWaitHandle(false, EventResetMode.AutoReset, SignalName);
        if (first) return true;
        _signal.Set();
        return false;
    }

    /// <summary>Calls <paramref name="show"/> (on the UI thread) whenever another copy is started.</summary>
    public void ListenForShow(Action show) =>
        _wait = ThreadPool.RegisterWaitForSingleObject(_signal!, (_, _) => Application.Current?.Dispatcher.BeginInvoke(show), null, Timeout.Infinite, false);

    /// <summary>Lets a restarted copy (language switch) take over.</summary>
    public void Release()
    {
        _wait?.Unregister(null);
        _wait = null;
        try { _mutex?.ReleaseMutex(); } catch (ApplicationException) { }
        _mutex?.Dispose();
        _mutex = null;
    }

    public void Dispose()
    {
        Release();
        _signal?.Dispose();
    }
}

/// <summary>The notification-area icon: double-click or "Open" shows the window, "Exit" quits.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly TaskbarIcon _icon;

    public TrayIcon(Action open, Action exit)
    {
        // Material Design 3 menu like the rest of the app (rounded surface, roomy rows, icons), not the plain Win32 look.
        var menu = new ContextMenu { MinWidth = 220, Padding = new Thickness(0, 6, 0, 6) };
        menu.SetResourceReference(FrameworkElement.StyleProperty, "MaterialDesignContextMenu");
        var openItem = Item(Loc.T("Tray.Open"), MaterialDesignThemes.Wpf.PackIconKind.OpenInApp, open);
        openItem.FontWeight = FontWeights.SemiBold;   // the default action (also a click on the icon)
        menu.Items.Add(openItem);
        var separator = new Separator { Margin = new Thickness(0, 4, 0, 4) };
        separator.SetResourceReference(FrameworkElement.StyleProperty, "MaterialDesignSeparator");
        menu.Items.Add(separator);
        menu.Items.Add(Item(Loc.T("Tray.Exit"), MaterialDesignThemes.Wpf.PackIconKind.Power, exit));
        _icon = new TaskbarIcon
        {
            ToolTipText = "Mail Vault MCP",
            IconSource = BitmapFrame.Create(new Uri("pack://application:,,,/Resources/MailVault.ico", UriKind.Absolute)),
            ContextMenu = menu,
            NoLeftClickDelay = true,
        };
        _icon.TrayMouseDoubleClick += (_, _) => open();
        _icon.TrayLeftMouseUp += (_, _) => open();
        _icon.ForceCreate(enablesEfficiencyMode: false);
    }

    private static MenuItem Item(string text, MaterialDesignThemes.Wpf.PackIconKind icon, Action action)
    {
        var item = new MenuItem
        {
            Header = text, Height = 40, Padding = new Thickness(16, 0, 24, 0),
            Icon = new MaterialDesignThemes.Wpf.PackIcon { Kind = icon, Width = 20, Height = 20, VerticalAlignment = VerticalAlignment.Center },
        };
        item.SetResourceReference(FrameworkElement.StyleProperty, "MaterialDesignMenuItem");
        item.Click += (_, _) => action();
        return item;
    }

    public void Notify(string message)
    {
        try { _icon.ShowNotification("Mail Vault MCP", message); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { Debug.WriteLine(ex.Message); }
    }

    public void Dispose() => _icon.Dispose();
}
