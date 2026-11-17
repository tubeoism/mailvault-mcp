using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MaterialDesignThemes.Wpf;

namespace MailVault.Desktop;

/// <summary>Small borderless window shown while the workspace database is opened / upgraded in the background.</summary>
public sealed class SplashWindow : Window
{
    public SplashWindow(string message)
    {
        Title = "Mail Vault CLI";
        Width = 420;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = true;
        SetResourceReference(BackgroundProperty, "MaterialDesign.Brush.Background");
        SetResourceReference(ForegroundProperty, "MaterialDesign.Brush.Foreground");
        FontFamily = new FontFamily("Segoe UI");

        var progress = new ProgressBar { IsIndeterminate = true, Height = 4, Margin = new Thickness(0, 16, 0, 0) };
        var title = new TextBlock { Text = "Mail Vault CLI", FontSize = 20, Margin = new Thickness(0, 0, 0, 6) };
        var text = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Opacity = 0.75 };
        var icon = new PackIcon { Kind = PackIconKind.ArchiveLockOutline, Width = 36, Height = 36, Margin = new Thickness(0, 0, 16, 0) };
        icon.SetResourceReference(ForegroundProperty, "MaterialDesign.Brush.Primary");

        var row = new DockPanel();
        DockPanel.SetDock(icon, Dock.Left);
        row.Children.Add(icon);
        var stack = new StackPanel();
        stack.Children.Add(title);
        stack.Children.Add(text);
        stack.Children.Add(progress);
        row.Children.Add(stack);

        Content = new Border
        {
            Padding = new Thickness(24),
            BorderThickness = new Thickness(1),
            Child = row,
        };
        ((Border)Content).SetResourceReference(Border.BorderBrushProperty, "MaterialDesign.Brush.Separator.Background");
    }
}
