using System.IO;
using MailVault.Core.Data;
using MailVault.Core.Setup;
using MailVault.Desktop.Services;

namespace MailVault.Desktop.Tests;

public class OverviewSnapshotTests
{
    [Fact]
    public void The_last_figures_come_back_for_the_same_workspace_only()
    {
        var folder = Directory.CreateTempSubdirectory("mv-overview").FullName;
        try
        {
            Assert.Null(OverviewSnapshot.Read(@"C:\vault", folder));
            new OverviewSnapshot(@"C:\vault", new PipelineStats { Emails = 12, Threads = 5 },
                [new OverviewStep(SetupStatus.Scan, SetupStepState.Done, true, false)], SetupStatus.TagDomains, false).Write(folder);

            var last = OverviewSnapshot.Read(@"c:\VAULT", folder)!;
            Assert.Equal((12L, 5L), (last.Stats.Emails, last.Stats.Threads));
            Assert.Equal(new OverviewStep(SetupStatus.Scan, SetupStepState.Done, true, false), Assert.Single(last.Steps));
            Assert.Equal(SetupStatus.TagDomains, last.NextId);
            Assert.Null(OverviewSnapshot.Read(@"C:\other", folder));

            File.WriteAllText(Path.Combine(folder, "overview.json"), "{ broken");
            Assert.Null(OverviewSnapshot.Read(@"C:\vault", folder));
        }
        finally { Directory.Delete(folder, true); }
    }
}
