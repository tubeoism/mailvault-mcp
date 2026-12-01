using System.Windows.Controls;
using System.Windows.Input;

namespace MailVault.Desktop.Controls;

/// <summary>
/// Drop-down with check boxes for picking several labels (clients, projects, topics), including "not labelled yet".
/// Bind its DataContext to a <see cref="ViewModels.MultiSelectFilter"/>.
/// </summary>
public partial class MultiSelectDropDown : UserControl
{
    public MultiSelectDropDown() => InitializeComponent();

    private ViewModels.MultiSelectFilter? Filter => DataContext as ViewModels.MultiSelectFilter;

    // A click on the field while the list is open first closes the list (StaysOpen=False); that click must not reopen it.
    private long _closedAt;

    private void Popup_Closed(object? sender, EventArgs e) => _closedAt = Environment.TickCount64;

    private void Toggle_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (Filter is not { IsEnabled: true } f) return;
        e.Handled = true;
        if (Environment.TickCount64 - _closedAt < 250) return;
        Toggle.Focus();
        f.IsOpen = !f.IsOpen;
    }

    private void Toggle_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var open = key is Key.Enter or Key.Space or Key.F4 || (key == Key.Down && Keyboard.Modifiers == ModifierKeys.Alt);
        if (!open || Filter is not { IsEnabled: true } f) return;
        f.IsOpen = true;
        e.Handled = true;
    }
}
