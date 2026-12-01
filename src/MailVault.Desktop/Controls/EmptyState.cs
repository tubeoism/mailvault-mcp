using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using MaterialDesignThemes.Wpf;

namespace MailVault.Desktop.Controls;

/// <summary>
/// The one look for "nothing here yet" on every page: a faint icon and a short centred message. While <see cref="IsBusy"/> it
/// shows a progress ring and <see cref="BusyText"/> instead (never "nothing found" while it is still looking).
/// Set <see cref="Text"/> / <see cref="BusyText"/> with DynamicResource so the language can change.
/// </summary>
public sealed class EmptyState : ContentControl
{
    public static readonly DependencyProperty IconProperty =
        DependencyProperty.Register(nameof(Icon), typeof(PackIconKind), typeof(EmptyState), new PropertyMetadata(PackIconKind.InboxOutline));
    public static readonly DependencyProperty TextProperty =
        DependencyProperty.Register(nameof(Text), typeof(string), typeof(EmptyState), new PropertyMetadata("", (d, _) => ((EmptyState)d).Refresh()));
    public static readonly DependencyProperty BusyTextProperty =
        DependencyProperty.Register(nameof(BusyText), typeof(string), typeof(EmptyState), new PropertyMetadata(null, (d, _) => ((EmptyState)d).Refresh()));
    public static readonly DependencyProperty IsBusyProperty =
        DependencyProperty.Register(nameof(IsBusy), typeof(bool), typeof(EmptyState), new PropertyMetadata(false, (d, _) => ((EmptyState)d).Refresh()));

    public PackIconKind Icon { get => (PackIconKind)GetValue(IconProperty); set => SetValue(IconProperty, value); }
    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public string? BusyText { get => (string?)GetValue(BusyTextProperty); set => SetValue(BusyTextProperty, value); }
    public bool IsBusy { get => (bool)GetValue(IsBusyProperty); set => SetValue(IsBusyProperty, value); }

    private readonly PackIcon _icon = new() { Width = 56, Height = 56, HorizontalAlignment = HorizontalAlignment.Center, Opacity = 0.4 };
    private readonly TextBlock _text = new()
    {
        TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 460, Opacity = 0.75, Margin = new Thickness(0, 8, 0, 0),
    };
    private readonly ProgressBar _ring = new() { IsIndeterminate = true, Margin = new Thickness(0, 12, 0, 0), Visibility = Visibility.Collapsed };

    public EmptyState()
    {
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;
        Margin = new Thickness(0, 16, 0, 16);
        Focusable = false;
        _icon.SetBinding(PackIcon.KindProperty, new Binding(nameof(Icon)) { Source = this });
        _ring.SetResourceReference(StyleProperty, "MaterialDesignCircularProgressBar");
        var panel = new StackPanel();
        panel.Children.Add(_icon);
        panel.Children.Add(_text);
        panel.Children.Add(_ring);
        Content = panel;
    }

    private void Refresh()
    {
        var busy = IsBusy;
        _text.Text = busy && !string.IsNullOrEmpty(BusyText) ? BusyText : Text;
        _ring.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        _icon.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
    }
}
