using System.Text.RegularExpressions;
using MailVault.Tests.Desktop;

namespace MailVault.Tests.Data;

/// <summary>
/// The final KEEP/DELETE decision is written once (SqlText.Final*): manual choice → retention rule → AI score. A query that
/// spells it out again can drift in order or stop matching the expression indexes.
/// </summary>
public class DispositionSqlTests
{
    [Fact]
    public void Queries_use_the_shared_final_disposition_expression()
    {
        var src = Path.Combine(ContrastTests.RepoRoot(), "src");
        var offenders = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .Where(f => Path.GetFileName(f) is not ("SqlText.cs" or "StateDatabase.cs"))
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"COALESCE\(\s*(\w+\.)?override_disposition", RegexOptions.IgnoreCase))
            .Select(Path.GetFileName).ToList();
        Assert.True(offenders.Count == 0, "Use SqlText.Final* instead of a literal COALESCE in: " + string.Join(", ", offenders));
    }
}
