using System.Windows;
using PstDistill.Desktop.ViewModels;

namespace PstDistill.Desktop;

public partial class MainWindow : Window
{
    public MainWindow(MainViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
    }
}
