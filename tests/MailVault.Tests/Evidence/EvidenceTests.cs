using System.Text.Json;
using Dapper;
using MailVault.Core;
using MailVault.Core.Agent;
using MailVault.Core.Domain;
using MailVault.Core.Evidence;
using MailVault.Core.Ingestion;
using MailVault.Tests.Analysis;

namespace MailVault.Tests.Evidence;

public class EvidenceTests
{
    private static readonly DateTime T = new(2024, 3, 4, 2, 0, 0, DateTimeKind.Utc);

    private sealed record Env(TempWorkspace Ws, WorkspaceOperations Ops) : IDisposable
    {
        public HoldService Holds => new(Ws.Repo);
        public void Dispose() => Ws.Dispose();
        public long Id(string subject)
        {
            using var c = Ws.Repo.Db.Open();
            return c.ExecuteScalar<long>("SELECT id FROM emails WHERE subject=@subject", new { subject });
        }
        public T1 Scalar<T1>(string sql, object? p = null)
        {
            using var c = Ws.Repo.Db.Open();
            return c.ExecuteScalar<T1>(sql, p)!;
        }
        public void Sql(string sql, object? p = null)
        {
            using var c = Ws.Repo.Db.Open();
            c.Execute(sql, p);
        }
        /// <summary>Marks an email DELETE by hand (purgeable as long as nothing holds it).</summary>
        public void MarkDelete(long id) =>
            Sql("INSERT INTO assessments(email_id, thread_id, retention_score, ai_disposition, override_disposition) SELECT id, thread_id, 1, 1, 1 FROM emails WHERE id=@id", new { id });
        public string Output => Path.Combine(Ws.Root, "Output", "Evidence");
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
                Mail.Msg("1", "Phí dịch vụ quý 1", "cfo@delta.vn", "an@acmefirm.com", T, "Chúng tôi chưa đồng ý mức phí.", "<f1@d>"),
                Mail.Msg("2", "RE: Phí dịch vụ quý 1", "an@acmefirm.com", "cfo@delta.vn", T.AddHours(5), "Phí theo hợp đồng đã ký.", "<f2@a>", "<f1@d>"),
                Mail.Msg("3", "Thư mời họp", "an@acmefirm.com", "binh@acmefirm.com", T.AddDays(1), "Họp 9h.", "<m1@a>"),
            ],
        });
        var p = new IngestionPipeline(ws.Repo, ws.Workspace, f);
        await p.IngestAsync([path], null, null, CancellationToken.None);
        p.BuildThreads(null);
        p.Classify(null, CancellationToken.None);
        return new Env(ws, new WorkspaceOperations(ws.Repo, ws.Workspace));
    }

    [Fact]
    public async Task Stored_eml_files_get_their_byte_fingerprint_when_written()
    {
        using var env = await SeedAsync();
        var id = env.Id("Phí dịch vụ quý 1");
        var (sha, path) = (env.Scalar<string>("SELECT eml_sha256 FROM emails WHERE id=@id", new { id }), env.Scalar<string>("SELECT eml_path FROM emails WHERE id=@id", new { id }));
        Assert.Equal(EmlFingerprint.Of(env.Ws.Workspace.Resolve(path)).Sha256, sha);
        Assert.Equal(64, sha.Length);
    }

    [Fact]
    public async Task Held_emails_are_never_purged_until_the_hold_is_released()
    {
        using var env = await SeedAsync();
        var fee = env.Id("Phí dịch vụ quý 1");
        var meeting = env.Id("Thư mời họp");
        env.MarkDelete(fee);
        env.MarkDelete(meeting);

        var hold = env.Holds.Create("Tranh chấp phí — Delta", "Phí quý 1/2024", "Khách hàng khiếu nại");
        var thread = env.Scalar<long>("SELECT thread_id FROM emails WHERE id=@fee", new { fee });
        var added = env.Holds.Add(hold.Id, null, [thread], "toàn bộ luồng");
        Assert.Equal(1, added.ThreadsAdded);
        Assert.Equal(2, env.Holds.Require(hold.Id).Emails);

        Assert.Equal([meeting], env.Ws.Repo.GetDeletedEmails().Select(x => x.Id));
        Assert.Equal(1, env.Ws.Repo.CountHeldDeletedEmails());
        Assert.Equal(1, env.Ops.Purge(null).KeptByLegalHold);

        // An email that joins the held thread later is covered too.
        var own = env.Scalar<long>("SELECT thread_id FROM emails WHERE id=@meeting", new { meeting });
        env.Sql("UPDATE emails SET thread_id=@thread WHERE id=@meeting; UPDATE assessments SET thread_id=@thread WHERE email_id=@meeting",
            new { thread, meeting });                                                 // as a thread rebuild does, in one transaction
        Assert.Empty(env.Ws.Repo.GetDeletedEmails());
        env.Sql("UPDATE emails SET thread_id=@own WHERE id=@meeting; UPDATE assessments SET thread_id=@own WHERE email_id=@meeting", new { own, meeting });

        var preview = Assert.IsType<WritePreview>(env.Ops.ReleaseHold(hold.Id, "Đã giải quyết xong", null).Data);
        Assert.True(env.Holds.Require(hold.Id).IsOpen);                              // preview only
        Assert.Throws<ArgumentException>(() => env.Ops.ReleaseHold(hold.Id, "lý do khác", preview.ConfirmToken));
        var again = Assert.IsType<WritePreview>(env.Ops.ReleaseHold(hold.Id, "Đã giải quyết xong", null).Data);
        env.Ops.ReleaseHold(hold.Id, "Đã giải quyết xong", again.ConfirmToken);
        Assert.False(env.Holds.Require(hold.Id).IsOpen);
        Assert.Equal(2, env.Ws.Repo.GetDeletedEmails().Count);
        Assert.Throws<InvalidOperationException>(() => env.Holds.Add(hold.Id, [fee], null, null));

        var actions = env.Ws.Repo.GetAuditLog().Select(a => a.Action).ToList();
        Assert.Contains("hold.create", actions);
        Assert.Contains("hold.add", actions);
        Assert.Contains("hold.release", actions);
        Assert.Throws<ArgumentException>(() => env.Holds.Create("tranh chấp phí — delta", null, null));   // names are unique
    }

    [Fact]
    public async Task An_evidence_pack_is_verifiable_and_detects_any_change()
    {
        using var env = await SeedAsync();
        var hold = env.Holds.Create("Delta fee dispute", null, null);
        var fee = env.Id("Phí dịch vụ quý 1");
        var thread = env.Scalar<long>("SELECT thread_id FROM emails WHERE id=@fee", new { fee });
        env.Holds.Add(hold.Id, null, [thread], null);
        env.Sql("UPDATE emails SET subject=@s WHERE id=@fee", new { s = " \u00A0=HYPERLINK(1)", fee });

        var r = new EvidencePackService(env.Ws.Repo, env.Ws.Workspace).Export(env.Output, "", hold.Id, null);
        Assert.Equal(2, r.Emails);
        Assert.Equal(0, r.Missing);
        Assert.Equal(0, r.ChangedSinceStored);
        foreach (var f in new[] { "manifest.json", "manifest.json.sha256", "manifest.csv", "chain_of_custody.txt" })
            Assert.True(File.Exists(Path.Combine(r.Folder, f)), f);

        var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(r.Folder, "manifest.json"))).RootElement;
        var first = manifest.GetProperty("Items")[0];
        Assert.Equal("<f1@d>", first.GetProperty("MessageId").GetString());
        Assert.EndsWith("2024.pst", first.GetProperty("Sources")[0].GetProperty("Pst").GetString());
        Assert.Contains("matches", first.GetProperty("FingerprintCheck").GetString());
        Assert.Equal("Delta fee dispute", manifest.GetProperty("HoldName").GetString());

        Assert.True(EvidencePackService.Verify(r.Folder).Ok);
        Assert.Contains("\"' \u00A0=HYPERLINK(1)\"", File.ReadAllText(Path.Combine(r.Folder, "manifest.csv")));   // no formula, blanks or not

        var eml = Directory.GetFiles(Path.Combine(r.Folder, "emails"))[0];
        var bytes = File.ReadAllBytes(eml);
        bytes[^3] ^= 0x20;
        File.WriteAllBytes(eml, bytes);
        File.WriteAllText(Path.Combine(r.Folder, "emails", "extra.eml"), "x");
        var bad = EvidencePackService.Verify(r.Folder);
        Assert.False(bad.Ok);
        Assert.True(bad.ManifestIntact);
        Assert.Contains(bad.Problems, p => p.Problem.StartsWith("changed", StringComparison.Ordinal));
        Assert.Contains(bad.Problems, p => p.File.EndsWith("extra.eml", StringComparison.Ordinal));

        File.AppendAllText(Path.Combine(r.Folder, "manifest.json"), " ");
        Assert.False(EvidencePackService.Verify(r.Folder).ManifestIntact);
        Assert.Contains(env.Ws.Repo.GetAuditLog(), a => a.Action == "evidence.export");
    }

    [Fact]
    public async Task Purged_emails_are_listed_as_missing_and_store_changes_are_flagged()
    {
        using var env = await SeedAsync();
        var fee = env.Id("Phí dịch vụ quý 1");
        var meeting = env.Id("Thư mời họp");
        env.Sql("UPDATE emails SET purged=1 WHERE id=@meeting", new { meeting });
        var path = env.Ws.Workspace.Resolve(env.Scalar<string>("SELECT eml_path FROM emails WHERE id=@fee", new { fee }));
        File.AppendAllText(path, "\r\n");                                           // the store copy changed after ingest

        var r = new EvidencePackService(env.Ws.Repo, env.Ws.Workspace).Export(env.Output, "Mẫu", null, [fee, meeting]);
        Assert.Equal(1, r.Emails);
        Assert.Equal(1, r.Missing);
        Assert.Equal(1, r.ChangedSinceStored);
        Assert.Contains("_M", Path.GetFileName(r.Folder));
    }

    [Fact]
    public async Task The_fingerprint_job_records_missing_fingerprints_and_finds_changed_files()
    {
        using var env = await SeedAsync();
        env.Sql("UPDATE emails SET eml_sha256=NULL, eml_size=NULL");
        var first = new FingerprintService(env.Ws.Repo, env.Ws.Workspace).Run(verifyExisting: false);
        Assert.Equal(3, first.Hashed);
        Assert.Equal(0, env.Scalar<int>("SELECT COUNT(*) FROM emails WHERE eml_sha256 IS NULL"));

        var fee = env.Id("Phí dịch vụ quý 1");
        File.AppendAllText(env.Ws.Workspace.Resolve(env.Scalar<string>("SELECT eml_path FROM emails WHERE id=@fee", new { fee })), "x");
        var check = new FingerprintService(env.Ws.Repo, env.Ws.Workspace).Run(verifyExisting: true);
        Assert.Equal([fee], check.Changed);
        Assert.Equal(2, check.Verified);
    }

    [Fact]
    public async Task Evidence_is_never_written_into_the_source_folder()
    {
        using var env = await SeedAsync();
        var jobs = new JobManager(env.Ws.Workspace);
        // Any folder on the source list is read-only.
        var listed = Path.Combine(Path.GetTempPath(), "mailvault-src-" + Guid.NewGuid().ToString("N"));
        MailVault.Core.Sources.SourceList.Save(env.Ws.Repo, [new(listed)]);
        Assert.Throws<InvalidOperationException>(() =>
            env.Ops.StartEvidenceExport(jobs, null, [1], Path.Combine(listed, "Evidence"), null));
    }

    [Fact]
    public async Task Holding_a_thread_can_take_only_its_kept_emails()
    {
        using var env = await SeedAsync();
        var fee = env.Id("Phí dịch vụ quý 1");
        var reply = env.Id("RE: Phí dịch vụ quý 1");
        env.MarkDelete(fee);                                                         // reply is not decided yet
        var thread = env.Scalar<long>("SELECT thread_id FROM emails WHERE id=@fee", new { fee });

        env.Ws.Repo.SetSetting(MailVault.Core.Setup.WorkspaceSettings.HoldThreadScope, "keep");
        var hold = env.Holds.Create("Chỉ email giữ", null, null);
        var added = env.Holds.Add(hold.Id, null, [thread], null);
        Assert.Equal((1, 1), (added.ThreadsAdded, added.EmailsAdded));
        Assert.Equal([reply], env.Holds.Emails(hold.Id).Select(e => e.EmailId));
        Assert.Equal([fee], env.Ws.Repo.GetDeletedEmails().Where(x => x.Id == fee).Select(x => x.Id)); // the DELETE email stays purgeable
        Assert.Equal(["Chỉ email giữ"], env.Holds.OpenHoldsFor(thread));
        Assert.Equal([reply], env.Holds.HeldEmailsOfThread(thread));

        // Default (all): the whole thread, DELETE email included.
        var all = env.Holds.Create("Cả luồng", null, null);
        env.Holds.Add(all.Id, null, [thread], null, keepOnly: false);
        Assert.Equal(2, env.Holds.Require(all.Id).Emails);
        Assert.DoesNotContain(env.Ws.Repo.GetDeletedEmails(), x => x.Id == fee);
    }

    [Fact]
    public async Task Only_a_released_hold_can_be_deleted_and_the_audit_keeps_a_snapshot()
    {
        using var env = await SeedAsync();
        var fee = env.Id("Phí dịch vụ quý 1");
        var hold = env.Holds.Create("Vụ đã xong", "Phí 2024", null);
        env.Holds.Add(hold.Id, [fee], null, null);

        Assert.Throws<InvalidOperationException>(() => env.Holds.Delete(hold.Id, "huỷ"));          // still open
        Assert.Throws<InvalidOperationException>(() => env.Ops.DeleteHold(hold.Id, "huỷ", null));
        env.Holds.Release(hold.Id, "Đã giải quyết");

        var preview = Assert.IsType<WritePreview>(env.Ops.DeleteHold(hold.Id, "Không cần lưu nữa", null).Data);
        Assert.NotNull(env.Holds.Get(hold.Id));                                     // preview only
        env.Ops.DeleteHold(hold.Id, "Không cần lưu nữa", preview.ConfirmToken);
        Assert.Null(env.Holds.Get(hold.Id));
        Assert.Equal(0, env.Scalar<int>("SELECT COUNT(*) FROM hold_items WHERE hold_id=@id", new { id = hold.Id }));
        var audit = env.Scalar<string>("SELECT detail FROM audit_log WHERE action='hold.delete'");
        Assert.Contains("Vụ đã xong", audit);
        Assert.Contains("Không cần lưu nữa", audit);
    }

    [Fact]
    public async Task Merging_two_threads_of_the_same_hold_keeps_one_entry_and_the_protection()
    {
        using var env = await SeedAsync();
        var fee = env.Id("Phí dịch vụ quý 1");
        var reply = env.Id("RE: Phí dịch vụ quý 1");
        var meeting = env.Id("Thư mời họp");
        var a = env.Scalar<long>("SELECT thread_id FROM emails WHERE id=@fee", new { fee });
        var b = env.Scalar<long>("SELECT thread_id FROM emails WHERE id=@meeting", new { meeting });
        var hold = env.Holds.Create("Vụ Delta", null, null);
        env.Holds.Add(hold.Id, null, [a, b], null);

        env.Ws.Repo.ApplyThreads(new Dictionary<long, long> { [fee] = fee, [reply] = fee, [meeting] = fee });

        Assert.Equal([a], ThreadItems(env, hold.Id));
        env.MarkDelete(meeting);
        Assert.Empty(env.Ws.Repo.GetDeletedEmails());
    }

    private static List<long> ThreadItems(Env env, long holdId)
    {
        using var c = env.Ws.Repo.Db.Open();
        return c.Query<long>("SELECT thread_id FROM hold_items WHERE hold_id=@holdId AND kind='thread'", new { holdId }).ToList();
    }

    [Fact]
    public async Task One_email_cannot_be_taken_out_while_its_whole_thread_is_held()
    {
        using var env = await SeedAsync();
        var fee = env.Id("Phí dịch vụ quý 1");
        var thread = env.Scalar<long>("SELECT thread_id FROM emails WHERE id=@fee", new { fee });
        var hold = env.Holds.Create("Vụ Delta", null, null);
        env.Holds.Add(hold.Id, null, [thread], null);

        var ex = Assert.Throws<InvalidOperationException>(() => env.Holds.Remove(hold.Id, [fee], null, "nhầm"));
        Assert.Contains($"T{thread}", ex.Message);
        Assert.Throws<InvalidOperationException>(() => env.Ops.RemoveFromHold(hold.Id, [fee], null, "nhầm", null));   // told at the preview
        Assert.Equal(2, env.Holds.Require(hold.Id).Emails);
        Assert.True(env.Holds.Remove(hold.Id, [fee], [thread], "nhầm") > 0);
        Assert.Equal(0, env.Holds.Require(hold.Id).Emails);
    }

    [Fact]
    public async Task Orphaned_items_are_reported_for_open_holds_only()
    {
        using var env = await SeedAsync();
        var hold = env.Holds.Create("Vụ Delta", null, null);
        env.Sql("INSERT INTO hold_items(hold_id, kind, thread_id, added_by, added_utc) VALUES(@Id, 'thread', 999999, 'x', '2024-01-01')", new { hold.Id });
        long Orphans() => new MailVault.Core.Integrity.IntegrityService(env.Ws.Repo, env.Ws.Workspace).Run(new())
            .Checks.Single(c => c.Code == "thread_data_orphan").Count;
        Assert.Equal(1, Orphans());
        env.Holds.Release(hold.Id, "xong");
        Assert.Equal(0, Orphans());
    }

    [Fact]
    public async Task A_purge_removes_the_text_of_the_email_from_the_database_and_the_search_index()
    {
        using var env = await SeedAsync();
        var fee = env.Id("Phí dịch vụ quý 1");
        env.MarkDelete(fee);
        var r = new MailVault.Core.Export.ExportService(env.Ws.Repo, env.Ws.Workspace).PurgeDeleted();
        Assert.Equal(1, r.Purged);
        Assert.Equal("", env.Scalar<string>("SELECT body_text || body_delta FROM emails WHERE id=@fee", new { fee }));
        Assert.Equal("Phí dịch vụ quý 1", env.Scalar<string>("SELECT subject FROM emails WHERE id=@fee", new { fee }));   // threading still needs it
        Assert.Equal(0, env.Scalar<int>("SELECT COUNT(*) FROM email_fts WHERE email_fts MATCH '\"đồng ý\"'"));
    }
}
