using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;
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

    /// <summary>When the entry exists but starts another exe (the copy from the earlier installer), points it at this one.</summary>
    public static void Refresh()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        if (key?.GetValue(ValueName) is not string value || Environment.ProcessPath is not { } exe) return;
        if (!value.Contains(exe, StringComparison.OrdinalIgnoreCase)) Set(true);
    }
}

/// <summary>The "start with Windows" switch as the settings page uses it (tests replace it, so they never touch the registry).</summary>
public interface IStartupRegistration
{
    bool IsEnabled();
    void Set(bool enabled);
}

public sealed class WindowsStartup : IStartupRegistration
{
    public bool IsEnabled() => StartupRegistration.IsEnabled();
    public void Set(bool enabled) => StartupRegistration.Set(enabled);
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

/// <summary>
/// The notification-area icon: a click (or "Open") shows the window, "Exit" quits. A plain Windows menu, like other small
/// tray apps: a greyed status line (app and version), Open in bold as the default action, Exit. Uses the Windows Forms
/// NotifyIcon that ships with .NET (no extra library); it re-adds itself when Explorer restarts.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ContextMenuStrip _menu;
    private readonly Drawing.Font _bold;
    /// <summary>The icon read from the exe; null when the shared system icon is shown (not ours to dispose).</summary>
    private readonly Drawing.Icon? _ownIcon;

    public TrayIcon(Action open, Action exit)
    {
        var version = MailVault.Desktop.ViewModels.AppInfo.Version.Split('+')[0];
        var status = new Forms.ToolStripMenuItem($"Mail Vault MCP {version}") { Enabled = false };
        var openItem = new Forms.ToolStripMenuItem(Loc.T("Tray.Open"), null, (_, _) => Run(open));
        openItem.Font = _bold = new Drawing.Font(openItem.Font, Drawing.FontStyle.Bold);
        _menu = new Forms.ContextMenuStrip();
        _menu.Items.AddRange(
        [
            status,
            new Forms.ToolStripSeparator(),
            openItem,
            new Forms.ToolStripSeparator(),
            new Forms.ToolStripMenuItem(Loc.T("Tray.Exit"), null, (_, _) => Run(exit)),
        ]);
        _ownIcon = LoadIcon();
        _icon = new Forms.NotifyIcon { Icon = _ownIcon ?? Drawing.SystemIcons.Application, Text = "Mail Vault MCP", ContextMenuStrip = _menu, Visible = true };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) Run(open);
        };
    }

    public void Notify(string message)
    {
        try { _icon.ShowBalloonTip(5000, "Mail Vault MCP", message, Forms.ToolTipIcon.None); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { Debug.WriteLine(ex.Message); }
    }

    // A menu action must never bring down the message loop: errors only go to the log.
    private static void Run(Action action)
    {
        try { action(); }
        catch (Exception ex) { App.LogError("tray", ex); }
    }

    private static Drawing.Icon? LoadIcon()
    {
        try
        {
            if (Environment.ProcessPath is { } exe && Drawing.Icon.ExtractAssociatedIcon(exe) is { } icon) return icon;
        }
        catch (Exception ex) when (ex is ArgumentException or System.ComponentModel.Win32Exception or System.IO.IOException) { Debug.WriteLine(ex.Message); }
        return null;
    }

    public void Dispose()
    {
        _icon.Visible = false;   // no ghost icon in the tray after exit
        _icon.Dispose();
        _menu.Dispose();
        _ownIcon?.Dispose();
        _bold.Dispose();
    }
}
