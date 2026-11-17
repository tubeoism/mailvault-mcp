using System.Windows;
using MailVault.Desktop.ViewModels;

namespace MailVault.Desktop;

public partial class MainWindow : Window
{
    public MainWindow(MainViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
    }
}
