using System.Windows.Controls;

namespace MailVault.Desktop.Controls;

/// <summary>
/// Drop-down with check boxes for picking several labels (clients, projects, topics), including "not labelled yet".
/// Bind its DataContext to a <see cref="ViewModels.MultiSelectFilter"/>.
/// </summary>
public partial class MultiSelectDropDown : UserControl
{
    public MultiSelectDropDown() => InitializeComponent();
}
