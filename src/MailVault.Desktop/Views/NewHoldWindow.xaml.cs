using System.Windows;
using MailVault.Desktop.Services;

namespace MailVault.Desktop.Views;

/// <summary>Creates a legal hold (name, matter, reason) without leaving the page the user is on.</summary>
public partial class NewHoldWindow : Window
{
    public string HoldName => NameBox.Text.Trim();
    public string? Matter => string.IsNullOrWhiteSpace(MatterBox.Text) ? null : MatterBox.Text.Trim();
    public string? Reason => string.IsNullOrWhiteSpace(ReasonBox.Text) ? null : ReasonBox.Text.Trim();

    public NewHoldWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => NameBox.Focus();
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (HoldName.Length == 0)
        {
            MessageBox.Show(this, Loc.T("Review.HoldNeedName"), Loc.T("Evidence.NewHold"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        DialogResult = true;
    }
}
