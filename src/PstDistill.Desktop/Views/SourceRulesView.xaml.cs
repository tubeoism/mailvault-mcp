using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using PstDistill.Desktop.ViewModels;

namespace PstDistill.Desktop.Views;

public partial class SourceRulesView : UserControl
{
    public SourceRulesView()
    {
        InitializeComponent();
        // Controls that receive focus during start-up scroll the page; always open at the top.
        Loaded += (_, _) => Dispatcher.BeginInvoke(() => PageScroll.ScrollToTop(), System.Windows.Threading.DispatcherPriority.ContextIdle);
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is INotifyPropertyChanged o) o.PropertyChanged -= OnVmChanged;
            if (e.NewValue is INotifyPropertyChanged n) n.PropertyChanged += OnVmChanged;
        };
    }

    // PasswordBox.Password is not bindable (by design); push it to the view model manually.
    private void ApiKeyBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is SourceRulesViewModel vm) vm.ApiKeyInput = ApiKeyBox.Password;
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SourceRulesViewModel.ApiKeyInput) && sender is SourceRulesViewModel { ApiKeyInput: "" } && ApiKeyBox.Password.Length > 0)
            ApiKeyBox.Clear();
    }
}
