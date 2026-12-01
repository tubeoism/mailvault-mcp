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

    // Clicking the field while the list is open: the popup (StaysOpen=False) closes on the mouse-down, then the click would
    // toggle it open again. A click right after a close is swallowed, so the field toggles as expected.
    private long _closedAt;

    private void Popup_Closed(object? sender, EventArgs e) => _closedAt = Environment.TickCount64;

    private void Toggle_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (Environment.TickCount64 - _closedAt < 250) e.Handled = true;
    }

    /// <summary>F4 and Alt+Down open the list like a ComboBox (Space and Enter already toggle the button).</summary>
    private void Toggle_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.F4 || (key == Key.Down && Keyboard.Modifiers == ModifierKeys.Alt))
        {
            Toggle.IsChecked = true;
            e.Handled = true;
        }
    }
}
