using System.Windows;
using System.Windows.Controls;
using MaterialDesignThemes.Wpf;
using MailVault.Desktop.Services;
using MailVault.Desktop.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace MailVault.Desktop.Controls;

/// <summary>
/// Small "?" button placed next to a page or card title. Clicking it opens the help panel on <see cref="Topic"/>
/// (texts <c>Help.&lt;Topic&gt;.Title</c> / <c>Help.&lt;Topic&gt;.Body</c> in the string resources).
/// </summary>
public sealed class HelpButton : Button
{
    public static readonly DependencyProperty TopicProperty =
        DependencyProperty.Register(nameof(Topic), typeof(string), typeof(HelpButton), new PropertyMetadata(""));

    public string Topic
    {
        get => (string)GetValue(TopicProperty);
        set => SetValue(TopicProperty, value);
    }

    public HelpButton()
    {
        SetResourceReference(StyleProperty, "MaterialDesignIconButton");
        Width = 32;
        Height = 32;
        Padding = new Thickness(0);
        Margin = new Thickness(4, 0, 0, 0);
        VerticalAlignment = VerticalAlignment.Center;
        Focusable = true;
        var icon = new PackIcon { Kind = PackIconKind.HelpCircleOutline, Width = 20, Height = 20 };
        icon.SetResourceReference(ForegroundProperty, "MaterialDesign.Brush.Primary");
        Content = icon;
        SetResourceReference(ToolTipProperty, "Help.Tooltip");
        SetResourceReference(System.Windows.Automation.AutomationProperties.NameProperty, "Help.Tooltip");
    }

    protected override void OnClick()
    {
        base.OnClick();
        App.Services.GetService<HelpViewModel>()?.Show(Topic);
    }
}
