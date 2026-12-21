using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace MailVault.Desktop.Services;

/// <summary>A copy installed by the earlier Inno Setup installer (before self-update).</summary>
public sealed record LegacyCopy(string Uninstaller, string InstallFolder, bool AllUsers);

/// <summary>
/// Moving from the Inno Setup installer (up to 0.10.x) to the self-updating one. Both can be installed side by side: settings
/// (<c>%LOCALAPPDATA%\mailvault-mcp\settings.json</c>) and workspaces are shared and stay where they are, so nothing is copied.
/// Once the new copy runs, the user is offered to remove the old one (its own uninstaller, silent; an all-users copy asks
/// Windows for administrator rights once). Its uninstaller removes the "start with Windows" entry and its PATH entry, so
/// both are written again for the new copy, and AI tools still pointing at the old mailvault-mcp.exe are re-pointed.
/// </summary>
public static class LegacyInstall
{
    /// <summary>AppId of <c>installer/MailVault.iss</c> (Inno adds "_is1" to the uninstall key).</summary>
    public const string InnoAppId = "{00F21084-F4E6-4F9D-BAD8-906A5713DA6B}";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + InnoAppId + "_is1";

    /// <summary>The old copy, if its uninstall entry exists (per user, then all users 64/32-bit).</summary>
    public static LegacyCopy? Find()
    {
        foreach (var (hive, view, allUsers) in new[]
                 {
                     (RegistryHive.CurrentUser, RegistryView.Default, false),
                     (RegistryHive.LocalMachine, RegistryView.Registry64, true),
                     (RegistryHive.LocalMachine, RegistryView.Registry32, true),
                 })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var key = root.OpenSubKey(UninstallKey);
                if (key?.GetValue("UninstallString") is not string uninstall) continue;
                var exe = uninstall.Trim().Trim('"');
                var folder = key.GetValue("InstallLocation") as string ?? Path.GetDirectoryName(exe) ?? "";
                if (File.Exists(exe)) return new LegacyCopy(exe, folder.TrimEnd('\\'), allUsers);
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        }
        return null;
    }

    /// <summary>Runs the old uninstaller silently and waits for it. False when it could not run or the user refused elevation.</summary>
    public static bool Remove(LegacyCopy copy)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(copy.Uninstaller, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART")
            {
                // All-users copy: the uninstaller needs administrator rights (Windows asks once).
                UseShellExecute = true,
                Verb = copy.AllUsers ? "runas" : "",
            });
            if (p is null) return false;
            p.WaitForExit(TimeSpan.FromMinutes(3));
            return p.HasExited && Find() is null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }
    }
}
