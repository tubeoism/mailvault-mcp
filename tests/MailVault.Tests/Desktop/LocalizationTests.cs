using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace MailVault.Tests.Desktop;

/// <summary>
/// The desktop UI is bilingual (Resources/Strings.vi.xaml and Strings.en.xaml): both languages must have the same keys and
/// placeholders, every key the UI asks for must exist, and views must not carry hard-coded text.
/// </summary>
public sealed partial class LocalizationTests
{
    private static readonly string Desktop = Path.Combine(ContrastTests.RepoRoot(), "src", "MailVault.Desktop");
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static Dictionary<string, string> Strings(string lang) =>
        XDocument.Load(Path.Combine(Desktop, "Resources", $"Strings.{lang}.xaml")).Root!.Elements()
            .Where(e => e.Name.LocalName == "String")
            .ToDictionary(e => (string)e.Attribute(X + "Key")!, e => e.Value);

    private static IEnumerable<string> Files(string pattern) =>
        Directory.EnumerateFiles(Desktop, pattern, SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));

    [Fact]
    public void Both_languages_have_the_same_keys()
    {
        var vi = Strings("vi").Keys.ToHashSet();
        var en = Strings("en").Keys.ToHashSet();
        Assert.Empty(vi.Except(en));
        Assert.Empty(en.Except(vi));
    }

    [Fact]
    public void Both_languages_use_the_same_placeholders()
    {
        var vi = Strings("vi");
        var en = Strings("en");
        var mismatches = vi.Keys.Where(en.ContainsKey)
            .Where(k => !Placeholders(vi[k]).SetEquals(Placeholders(en[k])))
            .ToList();
        Assert.True(mismatches.Count == 0, "Placeholders differ: " + string.Join(", ", mismatches));
    }

    private static HashSet<string> Placeholders(string s) => [.. Placeholder().Matches(s).Select(m => m.Groups[1].Value)];

    [Fact]
    public void Every_string_key_used_by_the_ui_exists()
    {
        var keys = Strings("vi").Keys.ToHashSet();
        var missing = new List<string>();
        foreach (var file in Files("*.xaml").Where(f => !f.Contains("Resources")))
            foreach (Match m in DynamicResource().Matches(File.ReadAllText(file)))
            {
                var key = m.Groups[1].Value;
                if (key.StartsWith("MaterialDesign", StringComparison.Ordinal) || key.StartsWith("App.Brush", StringComparison.Ordinal)) continue;
                if (!keys.Contains(key)) missing.Add($"{Path.GetFileName(file)}: {key}");
            }
        foreach (var file in Files("*.cs"))
            foreach (Match m in LocCall().Matches(File.ReadAllText(file)))
            {
                var key = m.Groups[1].Value;
                // Loc.T("Setup.Step." + id): a prefix completed at run time; at least one key must start with it.
                var ok = key.EndsWith('.') ? keys.Any(k => k.StartsWith(key, StringComparison.Ordinal)) : keys.Contains(key);
                if (!ok) missing.Add($"{Path.GetFileName(file)}: {key}");
            }
        Assert.True(missing.Count == 0, "Missing string keys:\n" + string.Join("\n", missing.Distinct()));
    }

    [Fact]
    public void Every_help_topic_has_a_title_and_a_body()
    {
        var keys = Strings("vi").Keys.ToHashSet();
        var source = File.ReadAllText(Path.Combine(Desktop, "ViewModels", "HelpViewModel.cs"));
        var topics = HelpTopic().Matches(source).Select(m => m.Groups[1].Value).ToList();
        Assert.NotEmpty(topics);
        var missing = topics.SelectMany(t => new[] { $"Help.{t}.Title", $"Help.{t}.Body" }).Where(k => !keys.Contains(k)).ToList();
        Assert.Empty(missing);

        // Every HelpButton in the views points at a known topic.
        foreach (var file in Files("*.xaml"))
            foreach (Match m in HelpButton().Matches(File.ReadAllText(file)))
                Assert.Contains(m.Groups[1].Value, topics);
    }

    [Fact]
    public void Views_have_no_hard_coded_text()
    {
        var found = new List<string>();
        foreach (var file in Files("*.xaml").Where(f => !f.Contains("Resources")))
            foreach (Match m in LiteralText().Matches(File.ReadAllText(file)))
                if (Word().IsMatch(Entity().Replace(m.Groups[1].Value, "")))
                    found.Add($"{Path.GetFileName(file)}: {m.Value}");
        Assert.True(found.Count == 0, "Hard-coded text:\n" + string.Join("\n", found));
    }

    [GeneratedRegex(@"\{(\d+)(?:[,:][^}]*)?\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"\{DynamicResource\s+([\w.]+)\}")]
    private static partial Regex DynamicResource();

    [GeneratedRegex(@"Loc\.[TF]\(""([\w.]+)""")]
    private static partial Regex LocCall();

    [GeneratedRegex(@"new\(""(\w+)""\)")]
    private static partial Regex HelpTopic();

    [GeneratedRegex(@"HelpButton\s+Topic=""(\w+)""")]
    private static partial Regex HelpButton();

    /// <summary>Text, Content, Header, ToolTip, Title, hint, helper text or accessible name attributes holding a literal value (not a binding or resource).</summary>
    [GeneratedRegex(@"\b(?:Text|Content|Header|ToolTip|Title|HintAssist\.Hint|HintAssist\.HelperText|AutomationProperties\.(?:Name|HelpText))=""(?!\{)([^""]*)""")]
    private static partial Regex LiteralText();

    [GeneratedRegex(@"\p{L}{2,}")]
    private static partial Regex Word();

    /// <summary>XML entities such as &amp;lt; are symbols, not words.</summary>
    [GeneratedRegex(@"&\w+;|&#\d+;")]
    private static partial Regex Entity();
}
