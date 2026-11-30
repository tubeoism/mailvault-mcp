using System.Diagnostics;
using System.Windows;
using MaterialDesignThemes.Wpf;
using Microsoft.Win32;

namespace MailVault.Desktop.Services;

public interface IUiDialogs
{
    string? PickFolder(string title, string? initial);
    string? OpenFile(string title, string filter);
    /// <summary>Several files at once (empty when cancelled).</summary>
    IReadOnlyList<string> OpenFiles(string title, string filter);
    string? SaveFile(string title, string filter, string defaultName);
    bool Confirm(string title, string message);
    /// <summary>One of a few options (title + explanation each); null when cancelled.</summary>
    int? Choose(string title, string message, string okText, IReadOnlyList<(string Title, string Description)> options);
    /// <summary>Non-blocking notification (snackbar).</summary>
    void Info(string title, string message);
    void Error(string title, string message);
    void OpenPath(string path);
}

/// <summary>
/// Native file/folder pickers, modal confirmations for destructive or costly actions, and Material snackbars for
/// informational messages (best practice: don't interrupt the user for things that need no decision).
/// </summary>
public sealed class UiDialogs(SnackbarMessageQueue snackbar) : IUiDialogs
{
    public string? PickFolder(string title, string? initial)
    {
        var d = new OpenFolderDialog { Title = title, InitialDirectory = initial ?? "" };
        return d.ShowDialog() == true ? d.FolderName : null;
    }

    public string? OpenFile(string title, string filter)
    {
        var d = new OpenFileDialog { Title = title, Filter = filter };
        return d.ShowDialog() == true ? d.FileName : null;
    }

    public IReadOnlyList<string> OpenFiles(string title, string filter)
    {
        var d = new OpenFileDialog { Title = title, Filter = filter, Multiselect = true };
        return d.ShowDialog() == true ? d.FileNames : [];
    }

    public string? SaveFile(string title, string filter, string defaultName)
    {
        var d = new SaveFileDialog { Title = title, Filter = filter, FileName = defaultName };
        return d.ShowDialog() == true ? d.FileName : null;
    }

    public bool Confirm(string title, string message) =>
        MessageBox.Show(Application.Current?.MainWindow!, message, title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
            == MessageBoxResult.Yes;

    public int? Choose(string title, string message, string okText, IReadOnlyList<(string Title, string Description)> options)
    {
        var w = new Views.ChoiceWindow(title, message, okText, options) { Owner = Application.Current?.MainWindow };
        return w.ShowDialog() == true ? w.Chosen : null;
    }

    public void Info(string title, string message) =>
        snackbar.Enqueue(message, Loc.T("Common.Ok"), _ => { }, (object?)null, promote: false, neverConsiderToBeDuplicate: true,
            durationOverride: TimeSpan.FromSeconds(Math.Clamp(message.Length / 12, 4, 12)));

    public void Error(string title, string message) =>
        MessageBox.Show(Application.Current?.MainWindow!, message, title, MessageBoxButton.OK, MessageBoxImage.Error);

    public void OpenPath(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { Error("Mail Vault MCP", ex.Message); }
    }
}
