using System.Text.RegularExpressions;

namespace MailVault.Tests.Desktop;

/// <summary>Design rules for the desktop views that a compiler cannot check.</summary>
public sealed partial class XamlConsistencyTests
{
    private static readonly string Desktop = Path.Combine(ContrastTests.RepoRoot(), "src", "MailVault.Desktop");

    internal static IEnumerable<string> Xaml() =>
        Directory.EnumerateFiles(Desktop, "*.xaml", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));

    /// <summary>
    /// A brush whose colour is changed in code (ScoreBrushes) must never become a XAML resource: WPF freezes resources used
    /// inside templates and the next theme switch then throws "Cannot set a property … read-only state".
    /// </summary>
    [Fact]
    public void Mutable_brushes_are_not_xaml_resources()
    {
        var offenders = Xaml().Where(f => StaticBrush().IsMatch(File.ReadAllText(f))).Select(Path.GetFileName).ToList();
        Assert.True(offenders.Count == 0, "x:Static ScoreBrushes resource in: " + string.Join(", ", offenders));
    }

    [GeneratedRegex(@"<x:Static\s[^>]*ScoreBrushes\.")]
    private static partial Regex StaticBrush();
}
