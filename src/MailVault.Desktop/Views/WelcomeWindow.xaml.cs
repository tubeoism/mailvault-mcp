using System.IO;
using System.Windows;
using MailVault.Core;
using MailVault.Desktop.Services;
using Microsoft.Win32;

namespace MailVault.Desktop.Views;

/// <summary>
/// First start on this computer: asks where the workspace (extracted emails, database, exports) should live. Closing the
/// window keeps the default <c>Documents\mailvault-mcp</c>.
/// </summary>
public partial class WelcomeWindow : Window
{
    public string Folder { get; private set; }

    public WelcomeWindow(string initial)
    {
        InitializeComponent();
        Folder = initial;
        Show(initial);
    }

    private void Show(string folder)
    {
        Folder = folder;
        FolderBox.Text = folder;
        ExistingNote.Visibility = File.Exists(Path.Combine(folder, Core.Data.StateDatabase.FileName)) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var start = Directory.Exists(Folder) ? Folder : Path.GetDirectoryName(Folder) ?? "";
        var d = new OpenFolderDialog { Title = Loc.T("Src.PickWorkspace"), InitialDirectory = start };
        if (d.ShowDialog(this) == true) Show(d.FolderName);
    }

    private void OnStart(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    /// <summary>Shows the window and returns the chosen folder (the default when the window is closed).</summary>
    public static string Ask()
    {
        var w = new WelcomeWindow(Workspace.DefaultRoot);
        w.ShowDialog();
        return w.Folder;
    }
}
