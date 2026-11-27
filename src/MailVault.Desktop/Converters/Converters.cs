using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using MailVault.Core.Domain;

namespace MailVault.Desktop.Converters;

/// <summary>true ⇄ false (two-way), e.g. for the second radio button of a boolean choice.</summary>
public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
}

public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Score badge colour: 5/4 green, 3 amber, 2/1 red, none grey.</summary>
public sealed class ScoreToBrushConverter : IValueConverter
{
    private static readonly Brush High = Frozen("#2E7D32"), Mid = Frozen("#B26A00"), Low = Frozen("#C62828"), None = Frozen("#757575");

    private static SolidColorBrush Frozen(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        int and >= 4 => High,
        3 => Mid,
        int and >= 1 => Low,
        _ => None,
    };
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class GroupToTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        ThreadGroup.Client => Services.Loc.T("Group.Client"),
        ThreadGroup.Project => Services.Loc.T("Group.Project"),
        ThreadGroup.Internal => Services.Loc.T("Group.Internal"),
        ThreadGroup.Unclassified => Services.Loc.T("Group.Unclassified"),
        _ => value?.ToString() ?? "",
    };
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class NullOrEmptyToVisibilityConverter : IValueConverter
{
    /// <summary>Visible when the value is null/empty (use ConverterParameter=Invert for the opposite).</summary>
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool empty = value is null || value is string { Length: 0 } || value is System.Collections.ICollection { Count: 0 };
        if (parameter as string == "Invert") empty = !empty;
        return empty ? Visibility.Visible : Visibility.Collapsed;
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class ZeroToVisibilityConverter : IValueConverter
{
    /// <summary>Visible when the numeric value is 0 (empty state); ConverterParameter=Invert shows when non-zero.</summary>
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var zero = value is null || System.Convert.ToDouble(value, CultureInfo.InvariantCulture) == 0;
        if (parameter as string == "Invert") zero = !zero;
        return zero ? Visibility.Visible : Visibility.Collapsed;
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Visible when the bound index equals ConverterParameter (used for the navigation-rail content host).</summary>
public sealed class IndexToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is int i && int.TryParse(parameter as string, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) && i == p
            ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
