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
}
