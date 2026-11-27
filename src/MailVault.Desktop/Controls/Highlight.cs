using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace MailVault.Desktop.Controls;

/// <summary>
/// <c>controls:Highlight.Text="{Binding Snippet}"</c> on a TextBlock: shows a search snippet with the matched words
/// (wrapped in [ ] by the search index) in bold and highlighted.
/// </summary>
public static class Highlight
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text", typeof(string), typeof(Highlight), new PropertyMetadata(null, OnTextChanged));

    public static string? GetText(DependencyObject o) => (string?)o.GetValue(TextProperty);
    public static void SetText(DependencyObject o, string? value) => o.SetValue(TextProperty, value);

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock tb) return;
        tb.Inlines.Clear();
        var text = e.NewValue as string ?? "";
        var i = 0;
        while (i < text.Length)
        {
            var open = text.IndexOf('[', i);
            var close = open < 0 ? -1 : text.IndexOf(']', open + 1);
            if (open < 0 || close < 0) { tb.Inlines.Add(new Run(text[i..])); break; }
            if (open > i) tb.Inlines.Add(new Run(text[i..open]));
            var run = new Run(text[(open + 1)..close]) { FontWeight = FontWeights.SemiBold };
            run.SetResourceReference(TextElement.BackgroundProperty, "MaterialDesign.Brush.Primary.Light");
            run.SetResourceReference(TextElement.ForegroundProperty, "MaterialDesign.Brush.Primary.Light.Foreground");
            tb.Inlines.Add(run);
            i = close + 1;
        }
    }
}
