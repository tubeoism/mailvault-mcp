using System.IO;
using System.Windows;
using MailVault.Core;
using MailVault.Desktop.Services;
using Microsoft.Win32;

namespace MailVault.Desktop.Views;

/// <summary>
/// First start on this computer: asks where the workspace (extracted emails, database, exports) should live. Closing the
/// window keeps the default <c>Documents\mailvault-mcp</c>. Also asks again when settings.json is damaged
/// (<see cref="AskAgain"/>): closing the window then means "not now" and nothing is opened.
/// </summary>
public partial class WelcomeWindow : Window
{
    public string Folder { get; private set; }

    public WelcomeWindow(string initial, bool again = false)
    {
        InitializeComponent();
        if (again)
        {
            Heading.SetResourceReference(System.Windows.Controls.TextBlock.TextProperty, "Welcome.AgainTitle");
            Body.SetResourceReference(System.Windows.Controls.TextBlock.TextProperty, "Welcome.AgainBody");
        }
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

    /// <summary>settings.json is damaged: the folder the user confirms, or null when the window is closed.</summary>
    public static string? AskAgain(string? suggested)
    {
        var w = new WelcomeWindow(suggested ?? Workspace.DefaultRoot, again: true);
        return w.ShowDialog() == true ? w.Folder : null;
    }
}
