using System.Globalization;
using System.Xml.Linq;

namespace MailVault.Tests.Desktop;

/// <summary>
/// The desktop palettes (Resources/Palette.{Light|Dark}.xaml) must give readable text: every text/background pair used by
/// the UI reaches WCAG 2.x AA (4.5:1 for text, 3:1 for large text and UI parts such as borders and icons).
/// </summary>
public sealed class ContrastTests
{
    private const string B = "MaterialDesign.Brush.";
    private const string A = "App.Brush.";

    /// <summary>(text, background, minimum ratio).</summary>
    private static readonly (string Fg, string Bg, double Min)[] Pairs =
    [
        (B + "Foreground", B + "Background", 7),
        (B + "Foreground", B + "Card.Background", 7),
        (B + "ForegroundLight", B + "Background", 4.5),
        (B + "ForegroundLight", B + "Card.Background", 4.5),
        (B + "Primary.Foreground", B + "Primary", 4.5),
        (B + "Primary.Light.Foreground", B + "Primary.Light", 4.5),
        (B + "Primary.Dark.Foreground", B + "Primary.Dark", 4.5),
        (B + "Secondary.Foreground", B + "Secondary", 4.5),
        (B + "Secondary.Light.Foreground", B + "Secondary.Light", 4.5),
        (B + "Secondary.Dark.Foreground", B + "Secondary.Dark", 4.5),
        (B + "Primary", B + "Background", 4.5),          // text buttons, links, accents
        (B + "Primary", B + "Card.Background", 4.5),
        (B + "Secondary", B + "Card.Background", 3),
        (B + "Foreground", A + "Nav", 7),
        (A + "NavSelected.Foreground", A + "NavSelected", 4.5),
        (A + "Success", B + "Card.Background", 4.5),
        (A + "Warning", B + "Card.Background", 4.5),
        (A + "Danger", B + "Card.Background", 4.5),
        (A + "Success", B + "Background", 4.5),
        (A + "Danger", B + "Background", 4.5),
        (A + "SuccessContainer.Foreground", A + "SuccessContainer", 4.5),
        (A + "WarningContainer.Foreground", A + "WarningContainer", 4.5),
        (A + "DangerContainer.Foreground", A + "DangerContainer", 4.5),
        (A + "InfoContainer.Foreground", A + "InfoContainer", 4.5),
        (A + "Score.Foreground", A + "Score.High", 4.5),
        (A + "Score.Foreground", A + "Score.Mid", 4.5),
        (A + "Score.Foreground", A + "Score.Low", 4.5),
        (A + "Score.Foreground", A + "Score.None", 4.5),
        (B + "Card.Border", B + "Card.Background", 1.3),  // decorative outline, M3 outline-variant
    ];

    public static TheoryData<string> Modes => new() { "Light", "Dark" };

    [Theory]
    [MemberData(nameof(Modes))]
    public void Every_text_and_background_pair_is_readable(string mode)
    {
        var palette = Load(mode);
        var failures = Pairs
            .Select(p => (p, Ratio: Ratio(palette[p.Fg], palette[p.Bg])))
            .Where(x => x.Ratio < x.p.Min)
            .Select(x => $"{x.p.Fg} on {x.p.Bg}: {x.Ratio:0.00} < {x.p.Min}")
            .ToList();
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Fact]
    public void Light_and_dark_palettes_define_the_same_keys()
    {
        Assert.Equal(Load("Light").Keys.Order(), Load("Dark").Keys.Order());
    }

    private static Dictionary<string, (double R, double G, double B)> Load(string mode)
    {
        var file = Path.Combine(RepoRoot(), "src", "MailVault.Desktop", "Resources", $"Palette.{mode}.xaml");
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        return XDocument.Load(file).Root!.Elements()
            .Where(e => e.Name.LocalName == "SolidColorBrush")
            .ToDictionary(e => (string)e.Attribute(x + "Key")!, e => Parse((string)e.Attribute("Color")!));
    }

    internal static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "MailVault.slnx"))) return d.FullName;
        throw new InvalidOperationException("Repository root not found.");
    }

    private static (double, double, double) Parse(string hex)
    {
        var h = hex.TrimStart('#');
        if (h.Length == 8) h = h[2..];   // #AARRGGBB: these palettes are opaque
        int v = int.Parse(h, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return ((v >> 16 & 255) / 255d, (v >> 8 & 255) / 255d, (v & 255) / 255d);
    }

    private static double Luminance((double R, double G, double B) c)
    {
        static double L(double v) => v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        return 0.2126 * L(c.R) + 0.7152 * L(c.G) + 0.0722 * L(c.B);
    }

    private static double Ratio((double, double, double) a, (double, double, double) b)
    {
        double la = Luminance(a), lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }
}
