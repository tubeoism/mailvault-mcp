using System.Windows;

namespace MailVault.Desktop.Views;

/// <summary>Asks the user to pick one of a few options (title + explanation each); the first is preselected.</summary>
public partial class ChoiceWindow : Window
{
    public sealed class Item
    {
        public required string Title { get; init; }
        public required string Description { get; init; }
        public bool IsChecked { get; set; }
    }

    private readonly List<Item> _items;

    public ChoiceWindow(string title, string message, string okText, IReadOnlyList<(string Title, string Description)> options)
    {
        InitializeComponent();
        Title = title;
        Heading.Text = title;
        Message.Text = message;
        Message.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        OkButton.Content = okText;
        _items = options.Select((o, i) => new Item { Title = o.Title, Description = o.Description, IsChecked = i == 0 }).ToList();
        Options.ItemsSource = _items;
    }

    /// <summary>Index of the chosen option after OK.</summary>
    public int Chosen => _items.FindIndex(i => i.IsChecked);

    private void OnOk(object sender, RoutedEventArgs e) => DialogResult = Chosen >= 0;
}
