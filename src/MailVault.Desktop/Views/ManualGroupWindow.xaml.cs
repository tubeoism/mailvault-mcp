using System.Windows;
using MailVault.Core.Domain;
using MailVault.Desktop.Services;

namespace MailVault.Desktop.Views;

/// <summary>
/// Puts one conversation in a group by hand: Client, Project or Internal, with the client / project / topic name (picked
/// from the rules or typed) and an optional note. A manual group always wins over the rules.
/// </summary>
public partial class ManualGroupWindow : Window
{
    private readonly IReadOnlyList<string> _clients, _projects, _topics;

    public ThreadGroup Group { get; private set; }
    public string EntityName => NameBox.Text.Trim();
    public string? Note => string.IsNullOrWhiteSpace(NoteBox.Text) ? null : NoteBox.Text.Trim();

    public ManualGroupWindow(ThreadRecord thread, IEnumerable<string> clients, IEnumerable<string> projects, IEnumerable<string> topics)
    {
        InitializeComponent();
        _clients = Distinct(clients);
        _projects = Distinct(projects);
        _topics = Distinct(topics);
        SubjectText.Text = thread.Subject;
        NoteBox.Text = thread.ClassOverrideNote ?? "";
        switch (thread.Group)
        {
            case ThreadGroup.Project: ProjectOption.IsChecked = true; NameBox.Text = thread.ProjectName ?? ""; break;
            case ThreadGroup.Internal: InternalOption.IsChecked = true; NameBox.Text = thread.InternalTopic ?? ""; break;
            default: ClientOption.IsChecked = true; NameBox.Text = thread.ClientName ?? ""; break;
        }
    }

    private static IReadOnlyList<string> Distinct(IEnumerable<string> names) =>
        names.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.CurrentCultureIgnoreCase).ToList();

    private void OnGroupChanged(object sender, RoutedEventArgs e)
    {
        if (NameBox is null) return;
        Group = ProjectOption.IsChecked == true ? ThreadGroup.Project : InternalOption.IsChecked == true ? ThreadGroup.Internal : ThreadGroup.Client;
        var text = NameBox.Text;
        NameBox.ItemsSource = Group switch { ThreadGroup.Project => _projects, ThreadGroup.Internal => _topics, _ => _clients };
        NameBox.Text = text;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (Group != ThreadGroup.Internal && EntityName.Length == 0)
        {
            MessageBox.Show(this, Loc.T("ManualGroup.NeedName"), Loc.T("ManualGroup.Title"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        DialogResult = true;
    }
}
