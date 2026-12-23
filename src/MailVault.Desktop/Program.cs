using System.Runtime.InteropServices;
using MailVault.Core;
using MailVault.Desktop.Services;
using Microsoft.Win32;
using Velopack;

namespace MailVault.Desktop;

/// <summary>
/// Entry point. Velopack runs first: its setup, updater and uninstaller start mailvault.exe with their own arguments, and
/// <see cref="VelopackApp.Run"/> then runs the hook and exits without showing any window. A downloaded update is installed
/// by <see cref="UpdateService.ApplyOnExit"/>, not at start-up, so it never replaces files under a running MCP server.
/// </summary>
public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        VelopackApp.Build()
            .SetAutoApplyOnStartup(false)
            .OnAfterInstallFastCallback(_ => InstallHooks.AfterInstall())
            .OnAfterUpdateFastCallback(_ => InstallHooks.AfterUpdate())
            .OnBeforeUninstallFastCallback(_ => InstallHooks.BeforeUninstall())
            .Run();

        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}

/// <summary>
/// Work done at Velopack's install / update / uninstall steps (no window, 30-second limit; a failure must never break the step).
/// The install folder (<c>…\current</c>) keeps its path across updates, so PATH and the Run entry stay valid.
/// </summary>
internal static class InstallHooks
{
    private static string AppFolder => AppContext.BaseDirectory.TrimEnd('\\', '/');

    /// <summary>Install: the <c>mailvault-mcp</c> command-line tool is reachable from any terminal (user PATH).</summary>
    public static void AfterInstall()
    {
        try { UserPath.Add(AppFolder); }
        catch (Exception) { /* PATH is a convenience: the app and the MCP server work without it */ }
        RemoveLeftovers();
    }

    /// <summary>Update: runs in the new version, for copies installed before a clean-up was added.</summary>
    public static void AfterUpdate() => RemoveLeftovers();

    /// <summary>The empty settings folder of the app before its rename (one with settings in it is migrated by the app).</summary>
    private static void RemoveLeftovers()
    {
        try { UserSettingsFile.Current().RemoveEmptyLegacyFolder(); }
        catch (Exception) { }
    }

    /// <summary>Uninstall: removes the PATH entry and the "start with Windows" entry. User data and settings are kept.</summary>
    public static void BeforeUninstall()
    {
        try { UserPath.Remove(AppFolder); }
        catch (Exception) { }
        try { StartupRegistration.Set(false); }
        catch (Exception) { }
    }
}

/// <summary>The current user's PATH (HKCU\Environment), edited as the Inno Setup installer did.</summary>
internal static class UserPath
{
    private const string Key = "Environment";

    public static void Add(string dir)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Key);
        var paths = key.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
        var next = PathList.Add(paths, dir);
        if (next == paths) return;
        key.SetValue("Path", next, RegistryValueKind.ExpandString);
        Broadcast();
    }

    public static void Remove(string dir)
    {
        using var key = Registry.CurrentUser.OpenSubKey(Key, writable: true);
        if (key?.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames) is not string paths) return;
        var next = PathList.Remove(paths, dir);
        if (next == paths) return;
        key.SetValue("Path", next, RegistryValueKind.ExpandString);
        Broadcast();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, UIntPtr wParam, string lParam, uint flags, uint timeout, out UIntPtr result);

    /// <summary>Tells running programs (Explorer, new terminals) that the environment changed.</summary>
    private static void Broadcast() =>
        _ = SendMessageTimeout(new IntPtr(0xFFFF), 0x001A, UIntPtr.Zero, "Environment", 0x0002, 2000, out _);
}

/// <summary>PATH text edits, kept pure for tests: entries compared case-insensitively, with or without a trailing backslash.</summary>
public static class PathList
{
    private static string Norm(string s) => s.Trim().TrimEnd('\\', '/');

    public static string Add(string paths, string dir)
    {
        var parts = paths.Split(';', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(p => string.Equals(Norm(p), Norm(dir), StringComparison.OrdinalIgnoreCase))) return paths;
        return paths.Length == 0 ? dir : paths.TrimEnd(';') + ";" + dir;
    }

    public static string Remove(string paths, string dir)
    {
        var parts = paths.Split(';', StringSplitOptions.RemoveEmptyEntries);
        var kept = parts.Where(p => !string.Equals(Norm(p), Norm(dir), StringComparison.OrdinalIgnoreCase)).ToArray();
        return kept.Length == parts.Length ? paths : string.Join(";", kept);
    }
}
