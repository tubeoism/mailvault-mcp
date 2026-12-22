using Dapper;
using MailVault.Core.Domain;
using MailVault.Core.Evidence;
using MailVault.Core.Ingestion;

namespace MailVault.Tests.Ingestion;

/// <summary>Every stored email has its own .eml, and the recorded SHA-256 is that of the file on disk.</summary>
public class StoreWriteTests
{
    private static readonly DateTime T = new(2024, 5, 1, 2, 0, 0, DateTimeKind.Utc);

    private static (TempWorkspace Ws, FakeMailSourceFactory Factory, IngestionPipeline Pipeline) Setup()
    {
        var ws = new TempWorkspace();
        var f = new FakeMailSourceFactory();
        return (ws, f, new IngestionPipeline(ws.Repo, ws.Workspace, f));
    }

    private static string Add(TempWorkspace ws, FakeMailSourceFactory f, string file, params SourceMessage[] mails)
    {
        var path = Path.Combine(ws.Root, file);
        File.WriteAllText(path, "x");
        f.Sources[path] = new FakeMailSource(path, new() { ["Inbox"] = [.. mails] })
        {
            EmlExtra = m => $"X-Copy: {file}/{m.SourceKey}\r\nX-Files: {string.Join(";", m.AttachmentNames)}\r\n",
        };
        return path;
    }

    private static SourceMessage Quote(string key, params string[] files) =>
        Mail.Msg(key, "Báo giá", "an@acmefirm.com", "b@delta.vn", T, "Gửi anh báo giá.", attachments: files);

    private static List<(string Names, string? Path, string? Sha)> Stored(TempWorkspace ws)
    {
        using var c = ws.Repo.Db.Open();
        return c.Query<(string, string?, string?)>("SELECT attachment_names, eml_path, eml_sha256 FROM emails ORDER BY id").ToList();
    }

    private static void AssertStoreMatches(TempWorkspace ws)
    {
        var rows = Stored(ws);
        Assert.Equal(rows.Count, rows.Select(r => r.Path).Distinct().Count());
        foreach (var (names, path, sha) in rows)
        {
            var full = ws.Workspace.Resolve(path!);
            Assert.True(File.Exists(full), $".eml of '{names}' is missing");
            Assert.Equal(EmlFingerprint.Of(full).Sha256, sha);
            Assert.Contains($"X-Files: {names}", File.ReadAllText(full));
        }
    }

    [Fact]
    public async Task Emails_that_differ_only_by_attachment_keep_their_own_eml_within_one_batch()
    {
        var (ws, f, p) = Setup();
        using var _ = ws;
        var path = Add(ws, f, "a.pst", Quote("1", "v1.pdf"), Quote("2", "v2.pdf"), Quote("3", "v3.pdf"));

        await p.IngestAsync([path], null, null, CancellationToken.None);

        Assert.Equal(3, Stored(ws).Count);
        AssertStoreMatches(ws);
    }

    [Fact]
    public async Task A_second_copy_in_the_same_batch_does_not_replace_the_stored_eml()
    {
        var (ws, f, p) = Setup();
        using var _ = ws;
        var path = Add(ws, f, "a.pst", Quote("1", "v1.pdf"), Quote("2", "v1.pdf"));

        await p.IngestAsync([path], null, null, CancellationToken.None);

        Assert.Single(Stored(ws));
        AssertStoreMatches(ws);
    }

    [Fact]
    public async Task Another_source_storing_the_same_email_meanwhile_does_not_change_the_recorded_file()
    {
        var (ws, f, p) = Setup();
        using var _ = ws;
        var first = Add(ws, f, "a.pst", Quote("1", "v1.pdf"));
        var second = Add(ws, f, "b.pst", Quote("1", "v1.pdf"));
        // b.pst looked the email up, found nothing, and is about to write it when a.pst is stored completely.
        f.Sources[second].BeforeEml = _ => p.IngestAsync([first], null, null, CancellationToken.None).GetAwaiter().GetResult();

        await p.IngestAsync([second], null, null, CancellationToken.None);

        Assert.Single(Stored(ws));
        AssertStoreMatches(ws);
    }

    [Fact]
    public async Task No_temporary_file_is_left_in_the_store()
    {
        var (ws, f, p) = Setup();
        using var _ = ws;
        var path = Add(ws, f, "a.pst", Quote("1", "v1.pdf"), Quote("2", "v1.pdf"), Quote("3", "v2.pdf"));
        await p.IngestAsync([path], null, null, CancellationToken.None);
        Assert.All(Directory.EnumerateFiles(ws.Workspace.StoreRoot, "*", SearchOption.AllDirectories), x => Assert.EndsWith(".eml", x));
    }

    /// <summary>A source whose folder list names the same path twice (PST folders may share a name).</summary>
    private sealed class TwinFolders(string path) : IMailSource
    {
        public string Path { get; } = path;
        public int Reads { get; private set; }
        public IReadOnlyList<SourceFolder> GetFolders() => [new("Projects", 2, 0), new("Projects", 3, 10)];
        public IEnumerable<SourceReadResult> ReadFolder(SourceFolder folder, IReadOnlySet<string> skipKeys, CancellationToken ct)
        {
            for (var i = 0; i < folder.ItemCount; i++)
            {
                var key = $"k{(int)folder.Handle + i}";
                if (skipKeys.Contains(key)) continue;
                Reads++;
                var m = Mail.Msg(key, "Thư " + key, "an@acmefirm.com", "b@delta.vn", T, "Nội dung " + key, folder: "Projects");
                yield return new SourceReadResult(new SourceEnvelope(m, s => s.Write("Subject: x\r\n\r\n"u8)), false, null, key);
            }
        }
        public void Dispose() { }
    }

    private sealed class OneSource(IMailSource source) : IMailSourceFactory
    {
        public bool CanOpen(string path) => true;
        public IMailSource Open(string path) => source;
    }

    [Fact]
    public async Task Two_folders_with_the_same_path_reconcile_and_are_not_read_again()
    {
        using var ws = new TempWorkspace();
        var path = Path.Combine(ws.Root, "a.pst");
        File.WriteAllText(path, "x");
        var src = new TwinFolders(path);
        var p = new IngestionPipeline(ws.Repo, ws.Workspace, new OneSource(src));
        await p.IngestAsync([path], null, null, CancellationToken.None);

        Assert.Equal(5, ws.Repo.GetStats().Emails);
        var report = new MailVault.Core.Integrity.IntegrityService(ws.Repo, ws.Workspace).Run(new());
        Assert.Equal(0, report.Checks.Single(c => c.Code == "folder_unaccounted").Count);
        Assert.Contains("Projects", ws.Repo.GetDoneFolders(1, new Dictionary<string, int> { ["Projects"] = 5 }));
    }

    [Fact]
    public async Task Repair_store_has_the_next_scan_restore_damaged_files_from_the_source()
    {
        var (ws, f, p) = Setup();
        using var _ = ws;
        var path = Add(ws, f, "a.pst", Quote("1", "v1.pdf"), Quote("2", "v2.pdf"),
            Mail.Msg("3", "Khác", "an@acmefirm.com", "b@delta.vn", T.AddDays(1), "Nội dung khác."),
            Mail.Msg("4", "Đang giữ", "an@acmefirm.com", "b@delta.vn", T.AddDays(2), "Nội dung giữ."));
        await p.IngestAsync([path], null, null, CancellationToken.None);
        p.BuildThreads(null);
        var repair = new StoreRepairService(ws.Repo, ws.Workspace);
        Assert.Empty(repair.Run(apply: false).Findings);

        // What older versions did: v2 written over v1, v2 itself nowhere; the fingerprint of v1 recorded afterwards.
        string Full(int i) => ws.Workspace.Resolve(Stored(ws)[i].Path!);
        File.Move(Full(1), Full(0), overwrite: true);
        using (var c = ws.Repo.Db.Open())
            c.Execute("UPDATE emails SET eml_sha256=@sha WHERE id=1", new { sha = EmlFingerprint.Of(Full(0)).Sha256 });
        File.AppendAllText(Full(2), "x");
        File.AppendAllText(Full(3), "x");
        var holds = new HoldService(ws.Repo);
        holds.Add(holds.Create("Vụ Delta", null, null).Id, [4], null, null);

        var dry = repair.Run(apply: false);
        Assert.Equal([(1L, StoreProblem.Suspect), (2, StoreProblem.Missing), (3, StoreProblem.Changed), (4, StoreProblem.Changed)],
            dry.Findings.Select(x => (x.EmailId, x.Problem)));
        Assert.Equal([true, true, true, false], dry.Findings.Select(x => x.Repairable));
        Assert.Equal("done", ws.Repo.GetSources().Single().Status);        // nothing written yet

        Assert.Equal(3, repair.Run(apply: true).Requeued);
        Assert.DoesNotContain(repair.Run(apply: false).Findings, x => !x.Held); // already queued
        await p.IngestAsync([path], null, null, CancellationToken.None);

        Assert.Equal("done", ws.Repo.GetSources().Single().Status);
        Assert.Empty(ws.Repo.GetOpenIssues());
        Assert.Equal(4, Stored(ws).Count);
        Assert.Equal([4L], repair.Run(apply: false).Findings.Select(x => x.EmailId));
        Assert.Contains("X-Files: v1.pdf", File.ReadAllText(Full(0)));
        Assert.Contains("X-Files: v2.pdf", File.ReadAllText(Full(1)));
        Assert.Contains(ws.Repo.GetAuditLog(20), a => a.Action == "store.repair");
    }
}
