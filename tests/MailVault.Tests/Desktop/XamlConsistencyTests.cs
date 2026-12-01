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

    /// <summary>
    /// Vietnamese text uses one tone placement (the classic one, as in Windows and Office): xóa, hủy, tùy, khóa — never
    /// xoá, huỷ, tuỳ, khoá. Checked in the UI strings and the skills the AI reads.
    /// </summary>
    [Fact]
    public void Vietnamese_text_uses_one_spelling()
    {
        var root = ContrastTests.RepoRoot();
        var files = new[] { Path.Combine(Desktop, "Resources", "Strings.vi.xaml") }
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "skills"), "*.md", SearchOption.AllDirectories));
        var offenders = files.SelectMany(f => NewTone().Matches(File.ReadAllText(f)).Select(m => $"{Path.GetFileName(f)}: {m.Value}")).Distinct().ToList();
        Assert.True(offenders.Count == 0, "Use xóa/hủy/tùy/khóa style: " + string.Join(", ", offenders.Take(20)));
    }

    [GeneratedRegex(@"\w*?(?<![qQ])(oá|oà|oả|oã|oạ|uý|uỳ|uỷ|uỹ|uỵ)(?!\p{L})", RegexOptions.IgnoreCase)]   // "quý" is right as it is
    private static partial Regex NewTone();
}
