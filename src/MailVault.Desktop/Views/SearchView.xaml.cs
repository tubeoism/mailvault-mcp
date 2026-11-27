using System.Windows.Controls;
using MailVault.Desktop.ViewModels;

namespace MailVault.Desktop.Views;

public partial class SearchView : UserControl
{
    public SearchView() => InitializeComponent();

    /// <summary>Emails / Threads / Attachments chips: switch the scope and search again with the same query.</summary>
    private void ScopeChips_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DataContext is not SearchViewModel vm) return;
        vm.Scope = ScopeChips.SelectedIndex;
        if (!string.IsNullOrWhiteSpace(vm.Query)) vm.RunCommand.Execute(null);
    }
}
