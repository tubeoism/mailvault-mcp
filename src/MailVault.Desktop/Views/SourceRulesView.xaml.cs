using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using MailVault.Desktop.ViewModels;

namespace MailVault.Desktop.Views;

public partial class SourceRulesView : UserControl
{
    public SourceRulesView()
    {
        InitializeComponent();
        // Controls that receive focus during start-up scroll the page; always open at the top.
        Loaded += (_, _) => Dispatcher.BeginInvoke(() => PageScroll.ScrollToTop(), System.Windows.Threading.DispatcherPriority.ContextIdle);
    }

}
