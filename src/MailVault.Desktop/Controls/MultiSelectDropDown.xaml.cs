using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using MailVault.Desktop.ViewModels;

namespace MailVault.Desktop.Controls;

/// <summary>
/// Multi-select filter for labels (clients, projects, topics), including "not labelled yet", built on a native ComboBox.
/// Bind its DataContext to a <see cref="MultiSelectFilter"/>.
/// </summary>
public partial class MultiSelectDropDown : UserControl
{
    public MultiSelectDropDown() => InitializeComponent();

    private MultiSelectFilter? Filter => DataContext as MultiSelectFilter;

    /// <summary>
    /// A row picked beside its check box (or with Enter): toggle it, put the summary back as the selection and keep the
    /// list open, so picking never replaces the summary text or closes the list. A click on the box itself is handled by
    /// the CheckBox and never selects the row.
    /// </summary>
    private void Box_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Filter is not { } f || Box.SelectedItem is not FilterEntry picked || picked.IsSummary) return;
        var open = Box.IsDropDownOpen;
        // Arrow keys on the closed box step through the entries: that is not a pick, just keep showing the summary.
        if (open) f.Pick(picked);
        Box.SelectedItem = f.SummaryEntry;
        if (open && picked is FilterOption)
            Dispatcher.BeginInvoke(() => Box.IsDropDownOpen = true, DispatcherPriority.Input);
    }
}
