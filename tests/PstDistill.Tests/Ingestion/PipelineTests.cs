using PstDistill.Core.Domain;
using PstDistill.Core.Ingestion;

namespace PstDistill.Tests.Ingestion;

public class PipelineTests
{
    private static readonly DateTime T = new(2024, 3, 1, 2, 0, 0, DateTimeKind.Utc);

    private static List<SourceMessage> Conversation(string prefix) =>
    [
        Mail.Msg(prefix + "1", "Hồ sơ quyết toán thuế TNDN 2023", "ketoan@abc.com.vn", "tu@acmefirm.com", T,
            "Chào anh, bên em gửi hồ sơ quyết toán.", "<q1@abc>", attachments: ["QT_TNDN_2023.xlsx"]),
        Mail.Msg(prefix + "2", "RE: Hồ sơ quyết toán thuế TNDN 2023", "tu@acmefirm.com", "ketoan@abc.com.vn", T.AddHours(3),
            "Cảm ơn chị, em sẽ rà soát và phản hồi trước 15/3.\n\nVào Th 6, 1 thg 3, 2024 lúc 09:00 Kế toán <ketoan@abc.com.vn> đã viết:\n> Chào anh, bên em gửi hồ sơ quyết toán.",
            "<q2@firm>", "<q1@abc>"),
        Mail.Msg(prefix + "3", "Meeting", "tu@acmefirm.com", "x@acmefirm.com", T, "", cls: "IPM.Schedule.Meeting.Request"),
    ];

    private static (TempWorkspace ws, IngestionPipeline p, FakeMailSourceFactory f) Setup()
    {
        var ws = new TempWorkspace();
        ws.Repo.SaveRules(new RuleSet
        {
            InternalDomains = [new() { Domain = "acmefirm.com" }],
            ClientDomains = [new() { Domain = "abc.com.vn", ClientName = "ABC" }],
        });
        var f = new FakeMailSourceFactory();
        return (ws, new IngestionPipeline(ws.Repo, ws.Workspace, f) { BatchSize = 2 }, f);
    }

    [Fact]
    public async Task Overlapping_backups_are_deduplicated_and_threaded()
    {
        var (ws, p, f) = Setup();
        using var _ = ws;
        var a = Path.Combine(ws.Root, "2023.pst");
        var b = Path.Combine(ws.Root, "2024.pst");
        File.WriteAllText(a, "x"); File.WriteAllText(b, "y");
        f.Sources[a] = new FakeMailSource(a, new() { ["Inbox"] = Conversation("a") });
        f.Sources[b] = new FakeMailSource(b, new() { ["Archive"] = Conversation("b") });   // same mails, other backup

        await p.IngestAsync([a, b], null, null, CancellationToken.None);
        p.BuildThreads(null);
        p.Classify(null, CancellationToken.None);

        var stats = ws.Repo.GetStats();
        Assert.Equal(2, stats.Emails);           // 2 notes, meeting request skipped
        Assert.Equal(4, stats.Occurrences);      // each found in both backups
        Assert.Equal(2, stats.Duplicates);
        Assert.Equal(2, stats.Skipped);
        Assert.Equal(1, stats.Threads);
        Assert.Equal(1, stats.Client);

        var thread = ws.Repo.QueryThreads().Single();
        Assert.Equal("ABC", thread.EntityName);
        var emails = ws.Repo.GetThreadEmailsWithAssessments(thread.Id);
        Assert.Equal("Cảm ơn chị, em sẽ rà soát và phản hồi trước 15/3.", emails[1].Email.BodyDelta);
        Assert.All(emails, e => Assert.True(File.Exists(ws.Workspace.Resolve(e.Email.EmlPath!))));
    }

    [Fact]
    public async Task Ingestion_resumes_after_a_crash_without_duplicates()
    {
        var (ws, p, f) = Setup();
        using var _ = ws;
        var path = Path.Combine(ws.Root, "2024.pst");
        File.WriteAllText(path, "x");
        var msgs = Enumerable.Range(1, 7).Select(i => Mail.Msg("k" + i, "Subject " + i, "a@acmefirm.com", "b@acmefirm.com",
            T.AddMinutes(i), "Body " + i)).ToList();
        var src = new FakeMailSource(path, new() { ["Inbox"] = msgs }) { FailWhen = m => m.SourceKey == "k6" };
        f.Sources[path] = src;

        await p.IngestAsync([path], null, null, CancellationToken.None);   // crashes at k6 → source marked failed
        Assert.Equal("failed", ws.Repo.GetSources().Single().Status);
        Assert.Equal(4, ws.Repo.GetStats().Emails);                          // batches of 2 committed before the crash

        src.FailWhen = null;
        await p.IngestAsync([path], null, null, CancellationToken.None);
        Assert.Equal("done", ws.Repo.GetSources().Single().Status);
        Assert.Equal(7, ws.Repo.GetStats().Emails);
        Assert.Equal(7, ws.Repo.GetStats().Occurrences);
    }

    [Fact]
    public async Task Missing_sender_addresses_are_backfilled_from_display_names()
    {
        var (ws, p, f) = Setup();
        using var _ = ws;
        var path = Path.Combine(ws.Root, "a.pst");
        File.WriteAllText(path, "x");
        var sent = Mail.Msg("s1", "Báo cáo", "x@y.z", "c@abc.com.vn", T, "Gửi chị báo cáo.");
        sent = new SourceMessage
        {
            SourceKey = sent.SourceKey, FolderPath = "Sent", MessageClass = "IPM.Note", Subject = sent.Subject, SenderName = "Tran Van An",
            SenderAddress = null, To = sent.To, SentDate = sent.SentDate, BodyText = sent.BodyText,
        };
        var received = Mail.Msg("r1", "Hello", "c@abc.com.vn", "an.tran@acmefirm.com", T.AddDays(1), "Hi");
        received = new SourceMessage
        {
            SourceKey = "r1", FolderPath = "Inbox", MessageClass = "IPM.Note", Subject = "Hello", SenderAddress = "c@abc.com.vn",
            To = [new("Tran Van An(ACME)", "an.tran@acmefirm.com")], SentDate = received.SentDate, BodyText = "Hi",
        };
        f.Sources[path] = new FakeMailSource(path, new() { ["Inbox"] = [received, sent] });
        await p.IngestAsync([path], null, null, CancellationToken.None);
        p.BuildThreads(null);
        var e = ws.Repo.GetThreadEmailsWithAssessments(ws.Repo.QueryThreads().Single(t => t.Subject == "Báo cáo").Id).Single();
        Assert.Equal("an.tran@acmefirm.com", e.Email.SenderAddress);
    }

    [Fact]
    public void Workspace_inside_source_folder_is_rejected()
    {
        Assert.Throws<InvalidOperationException>(() =>
            new PstDistill.Core.Workspace(@"D:\Data\Email Archive by Year\work", [@"D:\Data\Email Archive by Year"]));
        _ = new PstDistill.Core.Workspace(@"D:\Data\email-processing", [@"D:\Data\Email Archive by Year"]);
    }

    [Fact]
    public void Lock_violation_is_recognised()
    {
        Assert.True(IngestionPipeline.IsLockViolation(new IOException("locked", unchecked((int)0x80070021))));
        Assert.False(IngestionPipeline.IsLockViolation(new IOException("other", unchecked((int)0x80070005))));
    }
}
