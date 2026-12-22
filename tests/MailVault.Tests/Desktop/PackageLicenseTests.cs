using System.Xml.Linq;

namespace MailVault.Tests.Desktop;

/// <summary>Package versions whose licence would change the terms the app ships under.</summary>
public class PackageLicenseTests
{
    [Fact]
    public void PdfSharp_stays_on_the_MIT_licensed_6_2_line()
    {
        // From 6.5 PDFsharp/MigraDoc are AGPL-3.0 and need a runtime licence (see CLAUDE.md).
        var props = XDocument.Load(Path.Combine(ContrastTests.RepoRoot(), "Directory.Packages.props"));
        var v = props.Descendants("PackageVersion").Single(e => (string?)e.Attribute("Include") == "PDFsharp-MigraDoc").Attribute("Version")!.Value;
        Assert.StartsWith("6.2.", v);
    }

    [Fact]
    public void SixLabors_Fonts_stays_on_the_Apache_licensed_1_x_line()
    {
        // ClosedXML accepts [1.0, 3.0), but 2.x is under the Six Labors Split License. Every project's lock file is what ships.
        var files = Directory.GetFiles(ContrastTests.RepoRoot(), "packages.lock.json", SearchOption.AllDirectories);
        var versions = files.SelectMany(f =>
        {
            using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(f));
            return json.RootElement.GetProperty("dependencies").EnumerateObject().SelectMany(t => t.Value.EnumerateObject())
                .Where(p => p.Name == "SixLabors.Fonts").Select(p => p.Value.GetProperty("resolved").GetString()!).ToList();
        }).ToList();
        Assert.NotEmpty(versions);
        Assert.All(versions, v => Assert.StartsWith("1.", v));
    }
}
