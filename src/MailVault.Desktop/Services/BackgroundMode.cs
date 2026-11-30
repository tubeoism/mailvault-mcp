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
        var menu = new ContextMenu();
        var openItem = new MenuItem { Header = Loc.T("Tray.Open") };
        openItem.Click += (_, _) => open();
        var exitItem = new MenuItem { Header = Loc.T("Tray.Exit") };
        exitItem.Click += (_, _) => exit();
        menu.Items.Add(openItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(exitItem);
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

    public void Notify(string message)
    {
        try { _icon.ShowNotification("Mail Vault MCP", message); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { Debug.WriteLine(ex.Message); }
    }

    public void Dispose() => _icon.Dispose();
}
