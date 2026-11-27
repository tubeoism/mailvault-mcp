using Dapper;
using MailVault.Core.Agent;
using MailVault.Core.Domain;
using MailVault.Core.Ingestion;
using MailVault.Core.Search;
using MailVault.Core.Setup;
using MailVault.Tests.Analysis;

namespace MailVault.Tests.Search;

public class SearchTests
{
    private static readonly DateTime T = new(2024, 5, 6, 3, 0, 0, DateTimeKind.Utc);

    private sealed record Env(TempWorkspace Ws, WorkspaceOperations Ops) : IDisposable
    {
        public SearchService Svc => new(Ws.Repo);
        public void Dispose() => Ws.Dispose();
        public long EmailId(string subject)
        {
            using var c = Ws.Repo.Db.Open();
            return c.ExecuteScalar<long>("SELECT id FROM emails WHERE subject=@subject", new { subject });
        }
        public void Sql(string sql, object? p = null)
        {
            using var c = Ws.Repo.Db.Open();
            c.Execute(sql, p);
        }
    }

    private static async Task<Env> SeedAsync()
    {
        var ws = new TempWorkspace();
        ws.Repo.SaveRules(new RuleSet
        {
            InternalDomains = [new() { Domain = "acmefirm.com" }],
            ClientDomains = [new() { Domain = "delta.vn", ClientName = "Delta" }],
        });
        var path = Path.Combine(ws.Root, "2024.pst");
        File.WriteAllText(path, "x");
        var f = new FakeMailSourceFactory();
        f.Sources[path] = new FakeMailSource(path, new()
        {
            ["Inbox"] =
            [
                Mail.Msg("1", "Hợp đồng dịch vụ tư vấn thuế 2024", "cfo@delta.vn", "an@acmefirm.com", T,
                    "Gửi anh bản dự thảo hợp đồng. Phí dịch vụ theo phụ lục đính kèm.", "<h1@d>", attachments: ["PhuLuc_PhiDichVu.pdf"]),
                Mail.Msg("2", "RE: Hợp đồng dịch vụ tư vấn thuế 2024", "an@acmefirm.com", "cfo@delta.vn", T.AddHours(3),
                    "Chúng tôi đồng ý với điều khoản thanh toán.", "<h2@a>", "<h1@d>"),
                Mail.Msg("3", "Chuyển giá — hồ sơ xác định giá giao dịch liên kết", "ketoan@delta.vn", "an@acmefirm.com", T.AddDays(30),
                    "Nhờ anh rà soát hồ sơ chuyển giá năm 2023.", "<c1@d>"),
                Mail.Msg("4", "Lịch họp nội bộ", "an@acmefirm.com", "binh@acmefirm.com", T.AddDays(2), "Họp 9h thứ Hai về thuế nhà thầu.", "<n1@a>"),
            ],
        });
        var p = new IngestionPipeline(ws.Repo, ws.Workspace, f);
        await p.IngestAsync([path], null, null, CancellationToken.None);
        p.BuildThreads(null);
        p.Classify(null, CancellationToken.None);
        return new Env(ws, new WorkspaceOperations(ws.Repo, ws.Workspace));
    }

    [Fact]
    public async Task Words_typed_without_accents_find_vietnamese_text_ranked_by_relevance()
    {
        using var env = await SeedAsync();
        Assert.True(env.Svc.IndexComplete);                                   // new workspace: indexed as mail is stored

        var hits = env.Svc.SearchEmails("hop dong").Items;                    // "đồng" is reached through the đ variant
        Assert.Equal(2, hits.Count);
        Assert.All(hits, h => Assert.Contains("Hợp đồng", h.Subject));
        Assert.Contains("[", hits[0].Snippet);
        Assert.Equal("CLIENT", hits[0].Group);
        Assert.Equal("Delta", hits[0].Client);
        Assert.StartsWith($"E{hits[0].EmailId}/T", hits[0].Citation);

        Assert.Single(env.Svc.SearchEmails("chuyen gia").Items);
        Assert.Single(env.Svc.SearchEmails("PhuLuc_PhiDichVu").Items);       // attachment names are indexed
        Assert.Equal("Lịch họp nội bộ", Assert.Single(env.Svc.SearchEmails("thue -\"hop dong\"").Items).Subject);
        Assert.Equal(2, env.Svc.SearchEmails("\"thanh toan\" OR \"chuyen gia\"").Total);
        Assert.Single(env.Svc.SearchEmails("thue", new SearchFilters(Group: ThreadGroup.Internal)).Items);
        Assert.Empty(env.Svc.SearchEmails("thue", new SearchFilters(From: T.AddDays(40))).Items);
    }

    [Fact]
    public async Task Threads_match_through_their_emails_and_their_ai_summary()
    {
        using var env = await SeedAsync();
        var contract = env.Svc.SearchThreads("dieu khoan thanh toan").Items;
        var t = Assert.Single(contract);
        Assert.Equal(2, t.Emails);
        Assert.Contains("[thanh]", t.Snippet);

        env.Sql("UPDATE threads SET problem_context='Khách hàng hỏi về ưu đãi thuế TNDN cho dự án mở rộng.' WHERE id=@id", new { id = t.ThreadId });
        var byAi = Assert.Single(env.Svc.SearchThreads("uu dai TNDN").Items);
        Assert.Equal(t.ThreadId, byAi.ThreadId);
        Assert.True(byAi.Analysed);
    }

    [Fact]
    public async Task Cold_tier_and_purged_emails_are_hidden()
    {
        using var env = await SeedAsync();
        var id = env.EmailId("Lịch họp nội bộ");
        env.Sql("INSERT INTO assessments(email_id, thread_id, retention_score, ai_disposition) SELECT id, thread_id, 1, 1 FROM emails WHERE id=@id", new { id });
        Assert.Empty(env.Svc.SearchEmails("nha thau").Items);
        Assert.Empty(env.Svc.SearchThreads("nha thau").Items);
        Assert.Single(env.Svc.SearchEmails("nha thau", new SearchFilters(IncludeCold: true)).Items);
        Assert.Single(env.Svc.SearchThreads("nha thau", new SearchFilters(IncludeCold: true)).Items);

        env.Sql("UPDATE emails SET purged=1 WHERE id=@id", new { id });
        Assert.Empty(env.Svc.SearchEmails("nha thau", new SearchFilters(IncludeCold: true)).Items);
    }

    [Fact]
    public async Task Emails_stored_before_the_index_are_found_after_a_rebuild()
    {
        using var env = await SeedAsync();
        env.Sql("INSERT INTO email_fts(email_fts) VALUES('delete-all'); INSERT INTO thread_fts(thread_fts) VALUES('delete-all'); DELETE FROM settings WHERE key='search.index';");
        Assert.False(env.Svc.IndexComplete);
        Assert.Equal(SetupStepState.Pending, SetupStatus.Compute(env.Ws.Repo).Steps.Single(s => s.Id == SetupStatus.SearchIndex).State);
        Assert.Empty(env.Svc.SearchEmails("chuyen gia").Items);
        Assert.Contains(env.Ops.Search("chuyen gia").Warnings!, w => w.Contains("start_reindex"));

        var jobs = new JobManager(env.Ws.Workspace);
        var job = env.Ops.StartReindex(jobs);
        Assert.Equal(JobStatus.Succeeded, jobs.Wait(job.Id, TimeSpan.FromSeconds(30)).Status);
        Assert.True(env.Svc.IndexComplete);
        Assert.Single(env.Svc.SearchEmails("chuyen gia").Items);
        Assert.Single(env.Svc.SearchThreads("chuyen gia").Items);
    }

    [Fact]
    public void Upgrading_a_workspace_with_mail_adds_the_index_and_asks_for_one_rebuild()
    {
        var root = Path.Combine(Path.GetTempPath(), "mailvault-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var db = new MailVault.Core.Data.StateDatabase(Path.Combine(root, "mailvault_state.db"));
            db.Migrate(7);                                                    // a workspace from before search existed
            using (var c = db.Open())
                c.Execute("""
                    INSERT INTO emails(content_hash, subject, normalized_subject, body_text, body_delta, sent_utc)
                    VALUES ('h1', 'Hồ sơ chuyển giá 2023', 'ho so chuyen gia 2023', 'Rà soát hồ sơ chuyển giá.', 'Rà soát hồ sơ chuyển giá.', '2024-01-02 03:00:00')
                    """);
            db.Migrate();                                                     // v7 → current on a database that already holds mail
            var svc = new SearchService(new MailVault.Core.Data.Repository(db));
            Assert.False(svc.IndexComplete);
            Assert.Empty(svc.SearchEmails("chuyen gia").Items);
            svc.Rebuild();
            Assert.Single(svc.SearchEmails("chuyen gia").Items);
            Assert.Contains(Directory.GetFiles(Path.Combine(root, "backups")), f => f.Contains("before-v"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task An_email_is_read_in_full_with_its_source()
    {
        using var env = await SeedAsync();
        var d = env.Ops.GetEmail(env.EmailId("Hợp đồng dịch vụ tư vấn thuế 2024"));
        Assert.Equal("<h1@d>", d.MessageId);
        Assert.Contains("PhuLuc_PhiDichVu.pdf", d.Attachments);
        var src = Assert.Single(d.Sources);
        Assert.EndsWith("2024.pst", src.Pst);
        Assert.Equal("Inbox", src.Folder);
        Assert.True(d.EmlAvailable);
        Assert.Equal("Delta", d.Client);
        Assert.Throws<ArgumentException>(() => env.Ops.GetEmail(999_999));
    }

    [Theory]
    [InlineData("hợp đồng", "\"hợp\" AND \"đồng\"")]
    [InlineData("thue*", "\"thue\"*")]
    [InlineData("\"phí dịch vụ\"", "(\"phí dịch vụ\" OR \"phí địch vụ\")")]
    [InlineData("a OR b c", "(\"a\" OR \"b\") AND \"c\"")]
    [InlineData("vat -nhap", "(\"vat\") NOT (\"nhap\")")]
    [InlineData("NEAR(a b) ^x", "\"near(a\" AND \"b)\" AND \"^x\"")]
    [InlineData("dau", "(\"dau\" OR \"đau\")")]
    public void Queries_are_built_safely(string input, string expected) => Assert.Equal(expected, SearchQuery.Build(input));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("-only")]
    [InlineData("*** ---")]
    public void Empty_or_negative_only_queries_are_rejected(string input) => Assert.Throws<ArgumentException>(() => SearchQuery.Build(input));
}
