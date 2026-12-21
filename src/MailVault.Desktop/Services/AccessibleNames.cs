using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace MailVault.Desktop.Services;

/// <summary>
/// Names that screen readers (UI Automation) announce for controls WPF cannot name by itself.
/// <list type="bullet">
/// <item><see cref="FromContentProperty"/>: a button whose content is a panel (icon + text) has no name, because WPF only
/// uses plain string content. Once the button is loaded, the texts inside the panel become its name. Turned on in the shared
/// button styles; a button that sets <c>AutomationProperties.Name</c> itself keeps it.</item>
/// <item><see cref="CalendarButtonProperty"/>: the calendar button inside a DatePicker is announced as "Show Calendar" in
/// English whatever the app language; it gets the localized <c>Common.OpenCalendar</c> instead. Turned on in the DatePicker style.</item>
/// </list>
/// </summary>
public static class AccessibleNames
{
    public static readonly DependencyProperty FromContentProperty = DependencyProperty.RegisterAttached(
        "FromContent", typeof(bool), typeof(AccessibleNames), new PropertyMetadata(false, OnFromContentChanged));

    public static bool GetFromContent(DependencyObject d) => (bool)d.GetValue(FromContentProperty);
    public static void SetFromContent(DependencyObject d, bool value) => d.SetValue(FromContentProperty, value);

    private static void OnFromContentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element) return;
        // A handler per element: WPF raises Loaded only on elements that have one.
        element.Loaded -= NameFromContent;
        if (e.NewValue is true) element.Loaded += NameFromContent;
    }

    private static void NameFromContent(object sender, RoutedEventArgs e)
    {
        if (sender is not ContentControl { Content: Panel panel } control) return;
        if (!string.IsNullOrEmpty(AutomationProperties.GetName(control))) return;
        var text = NameOf(panel);
        if (text.Length > 0) AutomationProperties.SetName(control, text);
    }

    /// <summary>The texts of a panel's TextBlocks, in order, joined by spaces (nested panels included).</summary>
    internal static string NameOf(Panel panel) =>
        string.Join(" ", Texts(panel).Select(t => t.Trim()).Where(t => t.Length > 0));

    private static IEnumerable<string> Texts(Panel panel)
    {
        foreach (var child in panel.Children)
        {
            if (child is TextBlock block) yield return block.Text;
            else if (child is Panel inner)
                foreach (var t in Texts(inner)) yield return t;
        }
    }

    public static readonly DependencyProperty CalendarButtonProperty = DependencyProperty.RegisterAttached(
        "CalendarButton", typeof(bool), typeof(AccessibleNames), new PropertyMetadata(false, OnCalendarButtonChanged));

    public static bool GetCalendarButton(DependencyObject d) => (bool)d.GetValue(CalendarButtonProperty);
    public static void SetCalendarButton(DependencyObject d, bool value) => d.SetValue(CalendarButtonProperty, value);

    private static void OnCalendarButtonChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not DatePicker picker) return;
        picker.Loaded -= NameCalendarButton;
        if (e.NewValue is true) picker.Loaded += NameCalendarButton;
    }

    private static void NameCalendarButton(object sender, RoutedEventArgs e)
    {
        if (sender is not DatePicker picker) return;
        picker.ApplyTemplate();
        if (picker.Template?.FindName("PART_Button", picker) is ButtonBase button)
            AutomationProperties.SetName(button, Loc.T("Common.OpenCalendar"));
    }
}
