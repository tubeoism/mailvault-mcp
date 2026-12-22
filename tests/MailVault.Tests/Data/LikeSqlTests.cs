using System.Text.RegularExpressions;
using MailVault.Tests.Desktop;

namespace MailVault.Tests.Data;

/// <summary>
/// Text a person types is matched with SqlText.Contains, which escapes the wildcards '_' and '%' with '!'. A LIKE that
/// forgets ESCAPE '!' then looks for the escape character itself and misses an address such as "a_b@abc.com.vn".
/// </summary>
public partial class LikeSqlTests
{
    [GeneratedRegex(@"LIKE\s+@\w+(?!\s+ESCAPE\s+'!')\b", RegexOptions.IgnoreCase)]
    private static partial Regex Unescaped();

    [Fact]
    public void Every_like_on_a_parameter_names_the_escape_character()
    {
        var src = Path.Combine(ContrastTests.RepoRoot(), "src");
        var offenders = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .SelectMany(f => File.ReadLines(f).Select((l, i) => (l, at: $"{Path.GetFileName(f)}:{i + 1}")))
            .Where(x => Unescaped().IsMatch(x.l)).Select(x => x.at).ToList();
        Assert.True(offenders.Count == 0, "Add ESCAPE '!' (value from SqlText.Contains) at: " + string.Join(", ", offenders));
        Assert.Matches(Unescaped(), "x LIKE @abc OR y");
        Assert.DoesNotMatch(Unescaped(), "x LIKE @abc ESCAPE '!' OR y");
    }
}
