using System.Globalization;
using System.Windows;
using System.Windows.Markup;

namespace MailVault.Desktop.Services;

/// <summary>
/// Bilingual UI strings. Each language is a ResourceDictionary (Resources/Strings.vi.xaml, Strings.en.xaml) merged into
/// the application at start-up; XAML uses {DynamicResource Key} and code uses <see cref="T"/> / <see cref="F"/>.
/// Switching language restarts the app so every view, converter and number format is rebuilt consistently.
/// </summary>
public static class Loc
{
    public static readonly string[] Supported = ["vi", "en"];
    public static string Language { get; private set; } = "vi";

    /// <summary>Culture of the app language (vi-VN: 20.138 and dd/MM/yyyy; en-US: 20,138), used for every formatted text.</summary>
    public static CultureInfo Culture { get; private set; } = CultureInfo.GetCultureInfo("vi-VN");

    public static void Load(string? language)
    {
        Language = Supported.Contains(language) ? language! : "vi";
        var dict = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/mailvault;component/Resources/Strings.{Language}.xaml", UriKind.Absolute),
        };
        Application.Current.Resources.MergedDictionaries.Add(dict);

        var culture = Culture = CultureInfo.GetCultureInfo(Language == "vi" ? "vi-VN" : "en-US");
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
        // WPF bindings format numbers/dates with FrameworkElement.Language, not CurrentCulture.
        var lang = XmlLanguage.GetLanguage(culture.IetfLanguageTag);
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement), new FrameworkPropertyMetadata(lang));
        FrameworkContentElement.LanguageProperty.OverrideMetadata(typeof(System.Windows.Documents.TextElement), new FrameworkPropertyMetadata(lang));
    }

    public static string T(string key) => Application.Current?.TryFindResource(key) as string ?? key;

    public static string F(string key, params object?[] args) => string.Format(Culture, T(key), args);
}
