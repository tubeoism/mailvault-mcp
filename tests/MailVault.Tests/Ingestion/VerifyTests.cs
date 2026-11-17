using MailVault.Core.Domain;
using MailVault.Core.Ingestion;
using MailVault.Core.Integrity;

namespace MailVault.Tests.Ingestion;

public class VerifyTests
{
    private static readonly DateTime T = new(2024, 6, 1, 2, 0, 0, DateTimeKind.Utc);

    private static List<SourceMessage> Mails(string prefix, int n, string folder) =>
        Enumerable.Range(1, n).Select(i => Mail.Msg($"{prefix}{i}", $"Subject {prefix}{i}", "an@acmefirm.com", "binh@acmefirm.com",
            T.AddMinutes(i), $"Body {prefix}{i}", folder: folder)).ToList();

    private static (TempWorkspace ws, IngestionPipeline p, FakeMailSource src, FakeMailSourceFactory f, string path) Setup()
    {
        var ws = new TempWorkspace();
        ws.Repo.SaveRules(new RuleSet { InternalDomains = [new() { Domain = "acmefirm.com" }] });
        var path = Path.Combine(ws.Root, "2024.pst");
        File.WriteAllText(path, "x");
        var f = new FakeMailSourceFactory();
        var src = new FakeMailSource(path, new() { ["Inbox"] = Mails("i", 3, "Inbox"), ["Sent"] = Mails("s", 2, "Sent") });
        f.Sources[path] = src;
        return (ws, new IngestionPipeline(ws.Repo, ws.Workspace, f), src, f, path);
    }

    private static async Task Scan(IngestionPipeline p, string path)
    {
        await p.IngestAsync([path], null, null, CancellationToken.None);
        p.BuildThreads(null);
        p.Classify(null, CancellationToken.None);
    }

    private static long Count(IntegrityReport r, string code) => r.Checks.Single(c => c.Code == code).Count;

    [Fact]
    public async Task A_complete_scan_reconciles_with_the_source()
    {
        var (ws, p, _, f, path) = Setup();
        using var _ws = ws;
        await Scan(p, path);

        var report = new IntegrityService(ws.Repo, ws.Workspace, f).Run(new IntegrityOptions(LiveSources: true));
        Assert.True(report.IsClean, string.Join("; ", report.Checks.Where(c => c.Count > 0).Select(c => c.Code)));
        Assert.All(report.Folders, x => Assert.Equal(0, x.Unaccounted));
        Assert.Equal(5, Count(report, "thread_not_analysed"));   // info only

        var xlsx = Path.Combine(ws.Root, "Output", "r.xlsx");
        IntegrityService.WriteWorkbook(report, xlsx);
        Assert.True(File.Exists(xlsx));
    }

    [Fact]
    public async Task Unreadable_folders_missing_files_and_unscanned_folders_are_reported()
    {
        var (ws, p, src, f, path) = Setup();
        using var _ws = ws;
        src.BrokenFolders.Add("Sent");
        await Scan(p, path);
        // A .eml deleted outside the app, and a folder that appeared after the scan.
        var eml = ws.Repo.GetThreadEmailsWithAssessments(ws.Repo.QueryThreads().First().Id)[0].Email.EmlPath!;
        File.Delete(ws.Workspace.Resolve(eml));
        src.Folders["Archive"] = Mails("a", 4, "Archive");

        var report = new IntegrityService(ws.Repo, ws.Workspace, f).Run(new IntegrityOptions(LiveSources: true));
        Assert.False(report.IsClean);
        Assert.Equal(1, Count(report, "source_not_done"));
        Assert.Equal(1, Count(report, "folder_unaccounted"));      // Sent: 2 items, nothing stored
        Assert.Equal(1, Count(report, "ingest_issue"));
        Assert.Equal(1, Count(report, "eml_file_missing"));
        Assert.Equal(1, Count(report, "folder_not_scanned"));
        Assert.Equal(2, report.Folders.Single(x => x.FolderPath == "Sent").Unaccounted);
    }
}
