using MailVault.Core.Domain;
using MailVault.Core.Ingestion;

namespace MailVault.Tests.Ingestion;

/// <summary>Nothing read from a source may be lost silently: every item is stored, skipped on record, or an open issue.</summary>
public class IntegrityTests
{
    private static readonly DateTime T = new(2024, 5, 1, 2, 0, 0, DateTimeKind.Utc);

    private static List<SourceMessage> Mails(string prefix, int n, string folder = "Inbox") =>
        Enumerable.Range(1, n).Select(i => Mail.Msg($"{prefix}{i}", $"Subject {prefix}{i}", "an@acmefirm.com", "b@delta.vn",
            T.AddMinutes(i), $"Body {prefix}{i}", folder: folder)).ToList();

    private static (TempWorkspace ws, IngestionPipeline p, FakeMailSource src, string path) Setup(Dictionary<string, List<SourceMessage>> folders)
    {
        var ws = new TempWorkspace();
        var path = Path.Combine(ws.Root, "2024.pst");
        File.WriteAllText(path, "x");
        var f = new FakeMailSourceFactory();
        var src = new FakeMailSource(path, folders);
        f.Sources[path] = src;
        return (ws, new IngestionPipeline(ws.Repo, ws.Workspace, f) { BatchSize = 3 }, src, path);
    }

    private static void Touch(string path, string content)
    {
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));
    }

    [Fact]
    public async Task A_folder_that_cannot_be_read_is_not_marked_done_and_is_retried()
    {
        var (ws, p, src, path) = Setup(new() { ["Inbox"] = Mails("i", 4), ["Projects"] = Mails("p", 5, "Projects") });
        using var _ = ws;
        src.BrokenFolders.Add("Projects");

        await p.IngestAsync([path], null, null, CancellationToken.None);
        Assert.Equal("partial", ws.Repo.GetSources().Single().Status);
        Assert.Equal(4, ws.Repo.GetStats().Emails);
        Assert.Contains(ws.Repo.GetOpenIssues(), i => i.Kind == "folder" && i.FolderPath == "Projects");

        src.BrokenFolders.Clear();
        await p.IngestAsync([path], null, null, CancellationToken.None);
        Assert.Equal("done", ws.Repo.GetSources().Single().Status);
        Assert.Equal(9, ws.Repo.GetStats().Emails);
        Assert.Empty(ws.Repo.GetOpenIssues());
    }

    [Fact]
    public async Task Messages_that_fail_to_read_are_recorded_and_retried()
    {
        var (ws, p, src, path) = Setup(new() { ["Inbox"] = Mails("i", 6) });
        using var _ = ws;
        src.ErrorWhen = m => m.SourceKey is "i2" or "i5";

        await p.IngestAsync([path], null, null, CancellationToken.None);
        var s = ws.Repo.GetSources().Single();
        Assert.Equal("partial", s.Status);
        Assert.Equal(2, s.ErrorItems);
        Assert.Equal(["i2", "i5"], ws.Repo.GetOpenIssues().Select(i => i.SourceKey).Order());

        src.ErrorWhen = null;
        var before = src.ReadCount;
        await p.IngestAsync([path], null, null, CancellationToken.None);
        Assert.Equal(2, src.ReadCount - before);                // only the failed ones are read again
        s = ws.Repo.GetSources().Single();
        Assert.Equal("done", s.Status);
        Assert.Equal(0, s.ErrorItems);
        Assert.Equal(6, ws.Repo.GetStats().Emails);
    }

    [Fact]
    public async Task New_mail_in_an_already_scanned_folder_is_picked_up_when_the_pst_changes()
    {
        var (ws, p, src, path) = Setup(new() { ["Inbox"] = Mails("i", 3) });
        using var _ = ws;
        await p.IngestAsync([path], null, null, CancellationToken.None);
        Assert.Equal("done", ws.Repo.GetSources().Single().Status);

        // Unchanged file: nothing is read again.
        var before = src.ReadCount;
        await p.IngestAsync([path], null, null, CancellationToken.None);
        Assert.Equal(before, src.ReadCount);

        // Outlook adds two mails to the same folder.
        src.Folders["Inbox"].AddRange(Mails("n", 2));
        Touch(path, "xy");
        await p.IngestAsync([path], null, null, CancellationToken.None);
        Assert.Equal(2, src.ReadCount - before);                // existing keys are not re-read
        Assert.Equal(5, ws.Repo.GetStats().Emails);
        Assert.Equal("done", ws.Repo.GetSources().Single().Status);
    }

    [Fact]
    public async Task Non_email_items_are_recorded_and_not_read_again()
    {
        var mails = Mails("i", 2);
        mails.Add(Mail.Msg("cal1", "Meeting", "an@acmefirm.com", "b@delta.vn", T, "", cls: "IPM.Appointment"));
        var (ws, p, src, path) = Setup(new() { ["Inbox"] = mails });
        using var _ = ws;
        await p.IngestAsync([path], null, null, CancellationToken.None);
        Assert.Equal(1, ws.Repo.GetSources().Single().SkippedItems);

        src.Folders["Inbox"].AddRange(Mails("n", 1));
        Touch(path, "xy");
        var before = src.ReadCount;
        await p.IngestAsync([path], null, null, CancellationToken.None);
        Assert.Equal(1, src.ReadCount - before);
        var s = ws.Repo.GetSources().Single();
        Assert.Equal(1, s.SkippedItems);                         // counted once, not once per scan
        Assert.Equal(4, s.ProcessedItems);
    }

    [Fact]
    public async Task A_failed_eml_write_is_an_open_issue_and_is_healed_on_the_next_scan()
    {
        var (ws, p, src, path) = Setup(new() { ["Inbox"] = Mails("i", 2) });
        using var _ = ws;
        // A directory where the first .eml should go makes the write fail.
        var hash = MailVault.Core.Ingestion.EmailFactory.Create(src.Folders["Inbox"][0]).EmlPath!;
        var blocked = ws.Workspace.Resolve(hash);
        Directory.CreateDirectory(blocked);

        await p.IngestAsync([path], null, null, CancellationToken.None);
        Assert.Equal("partial", ws.Repo.GetSources().Single().Status);
        Assert.Contains(ws.Repo.GetOpenIssues(), i => i.Kind == "eml" && i.SourceKey == "i1");

        Directory.Delete(blocked);
        await p.IngestAsync([path], null, null, CancellationToken.None);
        Assert.Equal("done", ws.Repo.GetSources().Single().Status);
        Assert.True(File.Exists(blocked));
        Assert.Empty(ws.Repo.GetOpenIssues());
    }
}
