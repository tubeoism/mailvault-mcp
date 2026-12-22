using MailVault.Core;
using MailVault.Core.Agent;
using MailVault.Core.Data;
using MailVault.Core.Domain;
using MailVault.Core.Export;
using MailVault.Core.Ingestion;
using MailVault.Tests.Analysis;

namespace MailVault.Tests.Agent;

public class WorkspaceOperationsTests
{
    private static readonly DateTime T = new(2024, 5, 6, 3, 0, 0, DateTimeKind.Utc);

    private sealed record Env(TempWorkspace Ws, WorkspaceOperations Ops, IngestionPipeline Pipeline, FakeMailSourceFactory Factory, string Path) : IDisposable
    {
        public Repository Repo => Ws.Repo;
        public void Dispose() => Ws.Dispose();
        public void Reclassify() { Pipeline.BuildThreads(null); Pipeline.Classify(null, CancellationToken.None); }
    }

    private static async Task<Env> SeedAsync()
    {
        var ws = new TempWorkspace();
        ws.Repo.SaveRules(new RuleSet { InternalDomains = [new() { Domain = "acmefirm.com" }] });
        var path = Path.Combine(ws.Root, "2024.pst");
        File.WriteAllText(path, "x");
        var f = new FakeMailSourceFactory();
        f.Sources[path] = new FakeMailSource(path, new()
        {
            ["Inbox"] =
            [
                Mail.Msg("1", "Project Phoenix — danh mục tài liệu DD", "cfo@delta.vn", "an@acmefirm.com", T, "Gửi danh mục tài liệu.", "<p1@d>"),
                Mail.Msg("2", "RE: Project Phoenix — danh mục tài liệu DD", "an@acmefirm.com", "cfo@delta.vn", T.AddHours(2), "Đã nhận.", "<p2@f>", "<p1@d>"),
                Mail.Msg("3", "Project Phoenix — Q&A", "legal@lexpartners.vn", "an@acmefirm.com", T.AddDays(5), "Câu hỏi pháp lý.", "<p3@l>"),
                Mail.Msg("4", "Project Phoenix — báo cáo nháp", "an@acmefirm.com", "cfo@delta.vn", T.AddDays(20), "Báo cáo nháp.", "<p4@f>"),
                Mail.Msg("5", "Báo cáo thuế quý 1", "ketoan@abc.com.vn", "an@acmefirm.com", T, "Báo cáo quý 1.", "<q1@a>"),
                Mail.Msg("6", "Họp nội bộ", "an@acmefirm.com", "binh@acmefirm.com", T, "Họp 9h.", "<h1@f>"),
            ],
        });
        var p = new IngestionPipeline(ws.Repo, ws.Workspace, f);
        await p.IngestAsync([path], null, null, CancellationToken.None);
        var env = new Env(ws, new WorkspaceOperations(ws.Repo, ws.Workspace), p, f, path);
        env.Reclassify();
        return env;
    }

    [Fact]
    public async Task Tagging_a_client_moves_its_threads_after_reclassification()
    {
        using var env = await SeedAsync();
        Assert.Contains(env.Ops.ListDomains(minEmails: 1, tag: "NONE"), d => d.Key == "abc.com.vn");
        env.Ops.TagParticipants([new TagItem("abc.com.vn", "CLIENT", "ABC")]);
        env.Reclassify();
        var t = Assert.Single(env.Ops.SearchThreads(group: "CLIENT").Items);
        Assert.Equal("ABC", t.Client);
        Assert.Throws<ArgumentException>(() => env.Ops.TagParticipants([new TagItem("x.vn", "CLIENT")]));   // client name required
    }

    [Fact]
    public async Task A_suggested_engagement_can_be_set_up_from_its_parties()
    {
        using var env = await SeedAsync();
        var s = env.Ops.SuggestProjects(minThreads: 2);
        var delta = Assert.Single(s, x => x.Key == "delta.vn");
        Assert.Contains(delta.CodeNames, c => c.Contains("Phoenix", StringComparison.OrdinalIgnoreCase));

        env.Ops.UpsertProject(new ProjectInput("DD - Project Phoenix", "oneoff", "Omega", "", null, "2024-05-01", "2024-07-31"));
        env.Ops.SetProjectParties("DD - Project Phoenix",
            [new PartyInput("delta.vn", "target", "Delta"), new PartyInput("lexpartners.vn", "advisor", "Lex")], null);
        var ids = env.Ops.SearchThreads(domain: "delta.vn").Items.Select(x => x.Id).ToList();
        var preview = env.Ops.PreviewClassification(ids);
        Assert.All(preview, p => Assert.StartsWith("PROJECT/DD - Project Phoenix (KH: Omega)", p.Proposed));

        env.Reclassify();
        var dd = env.Ops.SearchThreads(group: "PROJECT").Items;
        Assert.Equal(3, dd.Count);                                       // delta threads + the law firm's Q&A
        Assert.All(dd, t => Assert.Equal("oneoff", t.ProjectKind));
        Assert.Equal(3, env.Ops.ListProjects().Single().Threads);
        Assert.Throws<ArgumentException>(() => env.Ops.UpsertProject(new ProjectInput("Kiểm toán", "recurring")));   // needs a client
        Assert.Throws<ArgumentException>(() => env.Ops.UpsertProject(new ProjectInput("X", "internal", null, "([bad", true)));
    }

    [Fact]
    public async Task Thread_details_are_paged_and_truncated()
    {
        using var env = await SeedAsync();
        var id = env.Ops.SearchThreads(text: "danh mục").Items.Single().Id;
        var v = env.Ops.GetThread(id, emailOffset: 1, emailLimit: 1, maxChars: 200);
        Assert.Single(v.Emails);
        Assert.Equal(1, v.EmailOffset);
        Assert.Contains("cfo@delta.vn", v.Participants);
        // every page names the people of the whole thread, and all pages together are the thread in order
        var whole = env.Ops.GetThread(id, emailLimit: 100);
        for (var i = 0; i < whole.Emails.Count; i++)
        {
            var page = env.Ops.GetThread(id, emailOffset: i, emailLimit: 1);
            Assert.Equal(whole.Participants, page.Participants);
            Assert.Equal(whole.Emails[i], Assert.Single(page.Emails));
        }
        Assert.Empty(env.Ops.GetThread(id, emailOffset: 999).Emails);
        using (var c = env.Repo.Db.Open())
            Dapper.SqlMapper.Execute(c, "UPDATE emails SET body_delta=@b WHERE thread_id=@id", new { b = new string('x', 201), id });
        foreach (var max in new[] { 200, 201 })
        {
            var e = env.Ops.GetThread(id, emailLimit: 1, maxChars: max).Emails[0];
            Assert.Equal((new string('x', max), max < 201), (e.Body, e.BodyTruncated));
        }
        var hits = env.Ops.SearchEmails(text: "pháp lý");
        Assert.Equal(1, hits.Total);
    }

    [Fact]
    public async Task Dispositions_by_thread_are_audited_and_purge_needs_confirmation()
    {
        using var env = await SeedAsync();
        var id = env.Ops.SearchThreads(text: "Họp nội bộ").Items.Single().Id;
        env.Repo.SaveAnalysis(id, "Họp", "[]", "fake", [new EmailAssessment { EmailId = 6, RetentionScore = 4, AiDisposition = Disposition.Keep, Rationale = "r" }]);
        env.Ops.SetDisposition(null, [id], "DELETE", "lịch họp, không cần lưu");
        Assert.Contains(env.Ops.AuditLog(), a => a.Action == "override" && a.Detail.Contains("lịch họp", StringComparison.Ordinal));

        var preview = env.Ops.Purge(null);
        Assert.Equal(1, preview.Emails);
        Assert.False(preview.Purged);
        Assert.NotNull(preview.ConfirmToken);
        Assert.Equal(6, env.Repo.GetStats().Emails);
        Assert.Throws<ArgumentException>(() => env.Ops.Purge("not-a-token"));
        var done = env.Ops.Purge(preview.ConfirmToken);
        Assert.True(done.Purged);
        Assert.NotNull(done.Backup);
        Assert.Equal(5, env.Repo.GetStats().Emails);
        Assert.Throws<ArgumentException>(() => env.Ops.Purge(preview.ConfirmToken));   // single use
    }

    [Fact]
    public async Task Many_dispositions_at_once_need_a_confirmed_preview()
    {
        using var env = await SeedAsync();
        env.Factory.Sources[env.Path] = new FakeMailSource(env.Path, new()
        {
            ["Bulk"] = Enumerable.Range(0, WorkspaceOperations.MaxUnconfirmedDispositions + 1).Select(i =>
                Mail.Msg($"b{i}", "Bản tin tuần", "news@delta.vn", "an@acmefirm.com", T.AddHours(i), $"Số {i}.", $"<b{i}@d>", i == 0 ? null : "<b0@d>")).ToList(),
        });
        File.WriteAllText(env.Path, "xx");
        await env.Pipeline.IngestAsync([env.Path], null, null, CancellationToken.None);
        env.Reclassify();
        var id = env.Ops.SearchThreads(text: "Bản tin tuần").Items.Single().Id;
        var ids = env.Repo.GetThreadEmails(id).Select(e => e.Id).ToArray();
        Assert.Equal(WorkspaceOperations.MaxUnconfirmedDispositions + 1, ids.Length);
        env.Repo.SaveAnalysis(id, "Bản tin", "[]", "fake", ids.Select(e => new EmailAssessment { EmailId = e, RetentionScore = 4, AiDisposition = Disposition.Keep, Rationale = "r" }).ToList());

        // counted after the thread is expanded: one id, more than 20 emails
        var preview = Assert.IsType<WritePreview>(Assert.IsType<ToolResult>(env.Ops.SetDisposition(null, [id], "DELETE", "bản tin", null)).Data);
        Assert.Empty(env.Repo.GetDeletedEmails());
        Assert.Throws<ArgumentException>(() => env.Ops.SetDisposition(null, [id], "KEEP", "bản tin", preview.ConfirmToken));   // another request
        preview = Assert.IsType<WritePreview>(Assert.IsType<ToolResult>(env.Ops.SetDisposition(null, [id], "DELETE", "bản tin", null)).Data);
        env.Ops.SetDisposition(null, [id], "DELETE", "bản tin", preview.ConfirmToken);
        Assert.Equal(ids.Length, env.Repo.GetDeletedEmails().Count);

        env.Ops.SetDisposition(ids[..WorkspaceOperations.MaxUnconfirmedDispositions], null, "KEEP", "xem lại", null);           // a few: at once
        Assert.Single(env.Repo.GetDeletedEmails());
    }

    [Fact]
    public async Task Filters_read_periods_and_names_the_same_way_everywhere()
    {
        using var env = await SeedAsync();
        // all seeded mail is from May-June 2024: "to=2024" must cover the whole year, not stop on 2 January
        Assert.Equal(env.Ops.SearchThreads().Total, env.Ops.SearchThreads(to: "2024").Total);
        Assert.Equal(6, env.Ops.SearchEmails(to: "2024", limit: 50).Total);
        Assert.Throws<ArgumentException>(() => env.Ops.SearchThreads(from: "05/2024"));
        Assert.Equal(0, env.Ops.SearchThreads(client: "%").Total);                  // a wildcard typed by the user is literal
        Assert.Throws<ArgumentException>(() => MailVault.Core.Analysis.AgentBridge.ParseGroup("CLIENTS"));
        Assert.Null(MailVault.Core.Analysis.AgentBridge.ParseGroup(""));
    }

    [Fact]
    public async Task Bulk_writes_from_the_agent_are_previewed_first()
    {
        using var env = await SeedAsync();
        // tags: preview shows the change, nothing is saved until the token comes back
        var tag = Assert.IsType<WritePreview>(env.Ops.TagParticipants([new TagItem("abc.com.vn", "CLIENT", "ABC")], null).Data);
        Assert.Empty(env.Repo.LoadRules().ClientDomains);
        Assert.Throws<ArgumentException>(() => env.Ops.TagParticipants([new TagItem("abc.com.vn", "CLIENT", "ABC Ltd")], tag.ConfirmToken));
        var again = Assert.IsType<WritePreview>(env.Ops.TagParticipants([new TagItem("abc.com.vn", "CLIENT", "ABC")], null).Data);
        env.Ops.TagParticipants([new TagItem("abc.com.vn", "CLIENT", "ABC")], again.ConfirmToken);
        Assert.Single(env.Repo.LoadRules().ClientDomains);

        // threshold: preview counts the flips, the write needs the token
        var meeting = env.Ops.SearchThreads(text: "Họp nội bộ").Items.Single().Id;
        env.Repo.SaveAnalysis(meeting, "Họp", "[]", "fake", [new EmailAssessment { EmailId = 6, RetentionScore = 2, AiDisposition = Disposition.Delete, Rationale = "r" }]);
        var th = Assert.IsType<WritePreview>(env.Ops.SetThreshold(2, null).Data);
        Assert.Contains("DeleteToKeep = 1", th.Changes.ToString());
        Assert.Equal(1, env.Repo.GetStats().Delete);
        env.Ops.SetThreshold(2, th.ConfirmToken);
        Assert.Equal(0, env.Repo.GetStats().Delete);

        // retention rule: preview counts matches, then the rule is stored
        var rule = Assert.IsType<WritePreview>(env.Ops.SetRetentionRule("DELETE", "subject", "họp nội bộ", null, null).Data);
        Assert.Contains("MatchingAssessedEmails = 1", rule.Changes.ToString());
        Assert.Empty(MailVault.Core.Analysis.RetentionRules.List(env.Repo));
        env.Ops.SetRetentionRule("DELETE", "subject", "họp nội bộ", null, rule.ConfirmToken);
        Assert.Single(MailVault.Core.Analysis.RetentionRules.List(env.Repo));
    }

    [Fact]
    public async Task Ingest_issues_are_listed_for_the_agent()
    {
        using var env = await SeedAsync();
        using (var c = env.Repo.Db.Open())
            Dapper.SqlMapper.Execute(c, """
                INSERT INTO ingest_issues(source_id, folder_path, source_key, kind, message, attempts, first_utc, last_utc)
                SELECT id, 'Inbox', 'k1', 'message', 'cannot open item', 2, '2024-05-06 00:00:00.000', '2024-05-07 00:00:00.000' FROM sources LIMIT 1
                """);
        var page = env.Ops.ListIngestIssues();
        var issue = Assert.Single(page.Items);
        Assert.Equal(2, issue.Attempts);
        Assert.Equal("message", issue.Kind);
    }

    [Fact]
    public async Task Agent_exports_do_not_reach_a_system_folder_through_a_junction()
    {
        using var env = await SeedAsync();
        // Folders that do not exist: a mistake here could not write anything there.
        var system = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "mailvault-test-" + Guid.NewGuid().ToString("N"));
        var free = Path.Combine(env.Ws.Root, "free");
        Directory.CreateDirectory(env.Ws.Workspace.OutputRoot);
        string link = Path.Combine(env.Ws.Root, "link"), inOutput = Path.Combine(env.Ws.Workspace.OutputRoot, "link"), harmless = Path.Combine(env.Ws.Root, "harmless");
        Assert.True(Setup.WorkspaceMoverTests.Junction(link, system));
        Assert.True(Setup.WorkspaceMoverTests.Junction(inOutput, system));
        Assert.True(Setup.WorkspaceMoverTests.Junction(harmless, free));
        try
        {
            foreach (var target in new[] { link, Path.Combine(link, "new"), Path.Combine(inOutput, "new") })
                Assert.Contains("cannot be written under", Assert.Throws<ArgumentException>(() => env.Ops.AgentOutput(target, "", folder: true)).Message);
            var ok = Path.Combine(harmless, "new");
            Assert.Equal(ok, env.Ops.AgentOutput(ok, "", folder: true));                 // a link to an ordinary folder is fine
            Assert.False(Directory.Exists(system));
        }
        finally
        {
            foreach (var l in new[] { link, inOutput, harmless }) Directory.Delete(l);   // the links only
        }
    }

    [Fact]
    public async Task Agent_exports_never_overwrite_or_land_in_system_folders()
    {
        using var env = await SeedAsync();
        var inOutput = Path.Combine(env.Ws.Workspace.OutputRoot, "x");
        Assert.Equal(inOutput, env.Ops.AgentOutput(inOutput, "", folder: true));
        var busy = Path.Combine(env.Ws.Root, "busy");
        Directory.CreateDirectory(busy);
        File.WriteAllText(Path.Combine(busy, "mine.docx"), "x");
        Assert.Throws<ArgumentException>(() => env.Ops.AgentOutput(busy, "", folder: true));
        Assert.Throws<ArgumentException>(() => env.Ops.AgentOutput(Path.Combine(busy, "mine.docx"), "", folder: false));
        var startup = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        Assert.Throws<ArgumentException>(() => env.Ops.AgentOutput(Path.Combine(startup, "MailVault"), "", folder: true));
        // network places: refused before anything contacts the host; a mapped drive can be read but gets no export
        foreach (var unc in new[] { @"\\host.invalid\share", "//host.invalid/share", @"\\?\UNC\host.invalid\share", @"\??\UNC\host.invalid\share", @"\\.\UNC\host.invalid\share", @"\\?\C:\x", @"C:\x\a.txt:hidden" })
        {
            Assert.Contains("not a plain path", Assert.Throws<ArgumentException>(() => env.Ops.AgentOutput(unc, "", folder: true)).Message);
            Assert.Contains("not a plain path", Assert.Throws<ArgumentException>(() => env.Ops.VerifyEvidence(unc)).Message);
            Assert.Contains("not a plain path", Assert.Throws<ArgumentException>(() => env.Ops.UpdateSettings(new Dictionary<string, string?> { ["semantic.model_dir"] = unc }, null)).Message);
            Assert.Contains("not a plain path", Assert.Throws<ArgumentException>(() => env.Ops.ExportProfile("client", "Delta", unc)).Message);
            var jobs = new JobManager(env.Ws.Workspace);
            Assert.Contains("not a plain path", Assert.Throws<ArgumentException>(() => env.Ops.StartScan(jobs, env.Factory, null, [unc], null)).Message);
        }
        var mapped = Path.Combine(env.Ws.Root, "mapped");
        Assert.Equal(mapped, env.Ops.AgentOutput(mapped, "", folder: true));
        env.Ops.DriveTypeOf = _ => DriveType.Network;
        Assert.Contains("network drive", Assert.Throws<ArgumentException>(() => env.Ops.AgentOutput(mapped, "", folder: true)).Message);
        Assert.Equal(mapped, env.Ops.AgentPath(mapped, output: false));
        Assert.Equal(inOutput, env.Ops.AgentOutput(inOutput, "", folder: true));      // the user's own workspace, wherever it is
        Assert.Equal("_CON.txt", MailVault.Core.Export.ExportService.Sanitize("CON.txt", 80, keepExtension: true));
    }

    [Fact]
    public async Task Confirmed_purge_removes_only_the_previewed_emails_and_respects_a_later_hold()
    {
        using var env = await SeedAsync();
        var meeting = env.Ops.SearchThreads(text: "Họp nội bộ").Items.Single().Id;
        var tax = env.Ops.SearchThreads(text: "Báo cáo thuế").Items.Single().Id;
        env.Repo.SaveAnalysis(meeting, "Họp", "[]", "fake", [new EmailAssessment { EmailId = 6, RetentionScore = 1, AiDisposition = Disposition.Delete, Rationale = "r" }]);
        env.Repo.SaveAnalysis(tax, "Thuế", "[]", "fake", [new EmailAssessment { EmailId = 5, RetentionScore = 4, AiDisposition = Disposition.Keep, Rationale = "r" }]);

        var preview = env.Ops.Purge(null);
        Assert.Equal(1, preview.Emails);
        env.Ops.SetDisposition([5], null, "DELETE", "đổi ý sau khi xem trước");       // decided after the preview: not purged
        var done = env.Ops.Purge(preview.ConfirmToken);
        Assert.Equal(1, done.Emails);
        Assert.Contains(env.Repo.GetDeletedEmails(), x => x.Id == 5);

        // a legal hold placed between preview and confirmation wins
        var next = env.Ops.Purge(null);
        var holds = new MailVault.Core.Evidence.HoldService(env.Repo);
        var hold = holds.Create("Tranh chấp — Delta", null, null);
        holds.Add(hold.Id, [5], null, null);
        var held = env.Ops.Purge(next.ConfirmToken);
        Assert.Equal(0, held.Emails);
        Assert.Equal(1, held.KeptByLegalHold);
    }

    [Fact]
    public async Task A_locked_eml_is_not_marked_purged()
    {
        using var env = await SeedAsync();
        var meeting = env.Ops.SearchThreads(text: "Họp nội bộ").Items.Single().Id;
        env.Repo.SaveAnalysis(meeting, "Họp", "[]", "fake", [new EmailAssessment { EmailId = 6, RetentionScore = 1, AiDisposition = Disposition.Delete, Rationale = "r" }]);
        var eml = env.Ws.Workspace.Resolve(env.Repo.GetDeletedEmails().Single().EmlPath!);
        PurgeResult r;
        using (new FileStream(eml, FileMode.Open, FileAccess.Read, FileShare.Read))     // e.g. open in Outlook
            r = new ExportService(env.Repo, env.Ws.Workspace).PurgeDeleted();
        Assert.Equal(new PurgeResult(0, 1), r);
        Assert.True(File.Exists(eml));
        Assert.Single(env.Repo.GetDeletedEmails());                                     // retried next time
        Assert.Equal(new PurgeResult(1, 0), new ExportService(env.Repo, env.Ws.Workspace).PurgeDeleted());
        Assert.False(File.Exists(eml));
    }

    [Fact]
    public async Task Jobs_run_in_the_background_hold_the_lock_and_report_results()
    {
        using var env = await SeedAsync();
        var jobs = new JobManager(env.Ws.Workspace);
        var job = env.Ops.StartReclassify(jobs, dryRun: true);
        // While it runs nothing else may write; afterwards the lock is released.
        var done = jobs.Wait(job.Id, TimeSpan.FromSeconds(30));
        Assert.Equal(JobStatus.Succeeded, done.Status);
        Assert.NotNull(done.Result);

        using (WorkspaceLock.Acquire(env.Ws.Workspace, "desktop"))
            Assert.Throws<WorkspaceBusyException>(() => env.Ops.StartReclassify(jobs, dryRun: false));

        var scan = env.Ops.StartScan(jobs, env.Factory, env.Ws.Root, [env.Path], null);
        Assert.Equal(JobStatus.Succeeded, jobs.Wait(scan.Id, TimeSpan.FromSeconds(30)).Status);
        Assert.Equal(2, jobs.List().Count(j => j.Status == JobStatus.Succeeded));
    }

    [Fact]
    public async Task Reanalysis_and_threshold_changes_are_applied()
    {
        using var env = await SeedAsync();
        var id = env.Ops.SearchThreads(text: "Họp nội bộ").Items.Single().Id;
        env.Repo.SaveAnalysis(id, "Họp", "[]", "fake", [new EmailAssessment { EmailId = 6, RetentionScore = 3, AiDisposition = Disposition.Keep, Rationale = "r" }]);
        env.Ops.SetThreshold(4);
        Assert.Equal(1, env.Repo.GetStats().Delete);
        env.Ops.ReanalyzeThreads([id]);
        Assert.Equal(AnalysisStatus.Pending, env.Repo.GetThread(id)!.AnalysisStatus);
        Assert.Null(env.Repo.GetThread(id)!.ProblemContext);
    }
}
