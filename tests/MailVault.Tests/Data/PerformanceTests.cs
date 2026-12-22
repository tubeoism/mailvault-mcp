using System.Diagnostics;
using Dapper;
using MailVault.Core;
using MailVault.Core.Data;
using MailVault.Core.Diagnostics;
using MailVault.Core.Domain;
using MailVault.Core.Ingestion;
using Microsoft.Data.Sqlite;

namespace MailVault.Tests.Data;

/// <summary>Perf is process-wide state: these tests do not run in parallel with each other.</summary>
[CollectionDefinition(nameof(PerfState), DisableParallelization = true)]
public sealed class PerfState;

[Collection(nameof(PerfState))]
public class PerfTests
{
    [Fact]
    public void Slow_scopes_are_logged_with_their_path_and_fast_ones_are_not()
    {
        using var ws = new TempWorkspace();
        var oldSlow = Perf.SlowMs;
        Perf.SlowMs = 50;
        Perf.Configure(ws.Workspace.LogsRoot, "test");
        try
        {
            using (Perf.Measure("perftest-fast")) { }
            using (Perf.Measure("perftest-outer"))
            using (var inner = Perf.Measure("perftest-slow"))
            {
                inner.Note("rows=3");
                Thread.Sleep(80);
            }
            var log = string.Concat(Directory.GetFiles(ws.Workspace.LogsRoot, "perf_*.log").Select(File.ReadAllText));
            Assert.DoesNotContain("perftest-fast", log);
            Assert.Contains("test bg ", log);
            Assert.Contains("perftest-outer > perftest-slow [rows=3]", log);
        }
        finally
        {
            Perf.SlowMs = oldSlow;
            Perf.Configure(null, "app");
        }
    }

    [Fact]
    public void The_scope_running_on_the_ui_thread_is_visible_to_the_monitor()
    {
        Perf.UiThreadId = Environment.CurrentManagedThreadId;
        try
        {
            Assert.Null(Perf.CurrentUiScope);
            using (Perf.Measure("perftest-page"))
            {
                using (Perf.Measure("perftest-query"))
                    Assert.Equal("perftest-page > perftest-query", Perf.CurrentUiScope);
                Assert.Equal("perftest-page", Perf.CurrentUiScope);
            }
            Assert.Null(Perf.CurrentUiScope);
            // Work on another thread never shows up as the UI scope.
            string? seen = "unset";
            var other = new Thread(() => { using var _ = Perf.Measure("perftest-background"); seen = Perf.CurrentUiScope; });
            other.Start();
            other.Join();
            Assert.Null(seen);
        }
        finally { Perf.UiThreadId = null; }
    }
}

public class BusyLimitTests
{
    [Fact]
    public async Task A_limited_write_gives_up_within_seconds_while_another_session_holds_the_lock()
    {
        using var ws = new TempWorkspace();
        var id = ws.Repo.UpsertSource(Path.Combine(ws.Root, "a.pst"), 1, DateTime.UtcNow);
        using var holder = new StateDatabase(ws.Workspace.DatabasePath).Open();
        using var tx = holder.BeginTransaction();
        holder.Execute("UPDATE sources SET total_items=1", transaction: tx);

        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<SqliteException>(() => Task.Run(() =>
        {
            using var limit = SqliteBusy.Limit(TimeSpan.FromSeconds(1));
            ws.Repo.SetSourceStatus(id, "running");
        }));
        Assert.True(SqliteBusy.IsBusy(ex));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"waited {sw.Elapsed}");   // not the 60 s timeout + 3 min retries
        tx.Rollback();

        ws.Repo.SetSourceStatus(id, "running");   // the limit applied only inside its scope
        Assert.Equal("running", ws.Repo.GetSources().Single().Status);
        Assert.Null(SqliteBusy.CurrentLimit);
    }
}

public class StatisticsIndexTests
{
    private static readonly DateTime T = new(2025, 3, 1, 8, 0, 0, DateTimeKind.Utc);

    private static List<string> Plan(TempWorkspace ws, string sql, object? args = null)
    {
        using var c = ws.Repo.Db.Open();
        return c.Query<(long, long, long, string Detail)>("EXPLAIN QUERY PLAN " + sql, args).Select(r => r.Detail).ToList();
    }

    [Theory]
    [InlineData("SELECT COUNT(*) FROM assessments WHERE COALESCE(override_disposition, rule_disposition, ai_disposition)=0", "ix_assess_disp")]
    [InlineData("SELECT COUNT(*) FROM assessments a WHERE a.thread_id=1 AND COALESCE(a.override_disposition, a.rule_disposition, a.ai_disposition)=1", "ix_assess_disp")]
    [InlineData("SELECT COUNT(*) FROM emails e WHERE e.purged = 0 AND e.eml_path IS NOT NULL AND e.attachment_count > 0", "ix_emails_attach")]
    [InlineData("SELECT status, COUNT(*) FROM attachment_texts GROUP BY status", "ix_att_texts_status")]
    [InlineData("SELECT t.client_name, COUNT(*), MAX(t.last_sent_utc) FROM threads t WHERE t.client_name IS NOT NULL AND t.client_name <> '' GROUP BY t.client_name COLLATE NOCASE", "ix_threads_client")]
    public void Statistics_read_only_covering_indexes(string sql, string index)
    {
        using var ws = new TempWorkspace();
        var plan = Plan(ws, sql);
        Assert.Contains(plan, p => p.Contains("COVERING INDEX " + index, StringComparison.Ordinal));
    }

    // The joins SearchService uses to count and rank matches must read only covering indexes, never email/assessment rows
    // (body_text and rationale come before the filtered columns).
    [Theory]
    [InlineData("SELECT COUNT(*) FROM email_fts JOIN emails e INDEXED BY ix_emails_search ON e.id = email_fts.rowid LEFT JOIN assessments a INDEXED BY ix_assess_search_cols ON a.email_id = e.id WHERE email_fts MATCH 'x' AND e.purged = 0 AND (a.email_id IS NULL OR COALESCE(a.override_disposition, a.rule_disposition, a.ai_disposition) <> 1)")]
    [InlineData("SELECT x.id, e.thread_id, e.sent_utc FROM attachment_fts JOIN attachments x INDEXED BY ix_attachments_search ON x.text_id = attachment_fts.rowid JOIN emails e INDEXED BY ix_emails_search ON e.id = x.email_id LEFT JOIN assessments a INDEXED BY ix_assess_search_cols ON a.email_id = e.id WHERE attachment_fts MATCH 'x' AND e.purged = 0 AND (a.email_id IS NULL OR COALESCE(a.override_disposition, a.rule_disposition, a.ai_disposition) <> 1)")]
    public void Search_joins_read_only_covering_indexes(string sql)
    {
        using var ws = new TempWorkspace();
        var plan = Plan(ws, sql);
        var lookups = plan.Where(p => p.StartsWith("SEARCH ", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(lookups);
        Assert.All(lookups, p => Assert.Contains("COVERING INDEX", p, StringComparison.Ordinal));
    }

    // Look-ups on the people of each email (list_domains, the domain filter of thread look-ups, email look-ups without words,
    // the email ids a submission must assess) read only ix_emails_people (v17), never the bodies.
    [Theory]
    [InlineData("SELECT thread_id, sender_name, sender_address, to_list, cc_list, bcc_list, subject, normalized_subject, sent_utc FROM emails INDEXED BY ix_emails_people WHERE purged=0")]
    [InlineData("SELECT COUNT(*) FROM threads t WHERE EXISTS (SELECT 1 FROM emails e INDEXED BY ix_emails_people WHERE e.purged=0 AND e.thread_id=t.id AND (e.sender_address LIKE '%x%' OR e.to_list LIKE '%x%' OR e.cc_list LIKE '%x%'))")]
    [InlineData("SELECT e.id FROM emails e INDEXED BY ix_emails_people WHERE e.purged=0 AND (e.sender_address LIKE '%x%' OR e.sender_name LIKE '%x%') ORDER BY e.sent_utc DESC, e.id DESC LIMIT 50")]
    [InlineData("SELECT id FROM emails INDEXED BY ix_emails_people WHERE purged=0 AND thread_id=1 ORDER BY sent_utc, id")]
    public void People_look_ups_read_only_the_people_index(string sql)
    {
        using var ws = new TempWorkspace();
        var plan = Plan(ws, sql);
        Assert.Contains(plan, p => p.Contains("COVERING INDEX ix_emails_people", StringComparison.Ordinal));
        Assert.DoesNotContain(plan, p => p is "SCAN emails" or "SCAN e");
    }

    // Insight progress is counted by the overview, the setup status and every claim (v21).
    [Theory]
    [InlineData(MailVault.Core.Knowledge.InsightService.Eligible)]
    [InlineData(MailVault.Core.Knowledge.InsightService.NeedsInsight)]
    public void Insight_progress_reads_only_covering_indexes(string condition)
    {
        using var ws = new TempWorkspace();
        var plan = Plan(ws, $"SELECT COUNT(*), SUM(t.insight_status = 1 AND t.insight_lease_until > @now) FROM {MailVault.Core.Knowledge.InsightService.ThreadsFast} WHERE {condition}",
            new { version = "1", now = T });
        var reads = plan.Where(p => p.StartsWith("SEARCH ", StringComparison.Ordinal) || p.StartsWith("SCAN ", StringComparison.Ordinal)).ToList();
        Assert.True(reads.Count >= 2);
        Assert.All(reads, p => Assert.Contains("COVERING INDEX", p, StringComparison.Ordinal));
    }

    [Fact]
    public void A_pooled_connection_keeps_its_settings_and_follows_the_wait_limit()
    {
        using var ws = new TempWorkspace();
        for (var i = 0; i < 3; i++)
        {
            using var c = ws.Repo.Db.Open();
            Assert.Equal(1, c.ExecuteScalar<int>("PRAGMA foreign_keys"));
            Assert.Equal("wal", c.ExecuteScalar<string>("PRAGMA journal_mode"));
            Assert.True(c.ExecuteScalar<long>("PRAGMA journal_size_limit") > 0);
            Assert.Equal(2, c.ExecuteScalar<int>("PRAGMA temp_store"));
            Assert.Equal(StateDatabase.MmapBytes, c.ExecuteScalar<long>("PRAGMA mmap_size"));
        }
        using (var c = new StateDatabase(ws.Repo.Db.Path, readOnly: true).Open())
            Assert.Equal(StateDatabase.MmapBytes, c.ExecuteScalar<long>("PRAGMA mmap_size"));
        int normal;
        using (var c = ws.Repo.Db.Open()) normal = c.ExecuteScalar<int>("PRAGMA busy_timeout");
        using (SqliteBusy.Limit(TimeSpan.FromMilliseconds(1200)))
        using (var c = ws.Repo.Db.Open()) Assert.True(c.ExecuteScalar<int>("PRAGMA busy_timeout") <= 1200);
        using (var c = ws.Repo.Db.Open()) Assert.Equal(normal, c.ExecuteScalar<int>("PRAGMA busy_timeout"));
    }

    [Fact]
    public void Time_spent_waiting_on_purpose_is_not_reported_as_slow()
    {
        using var scope = Perf.Measure("perftest-wait");
        Thread.Sleep(30);
        Assert.Same(scope, Perf.Active);
        scope.Exclude(TimeSpan.FromMinutes(1));
        Assert.True(scope.Elapsed < TimeSpan.Zero);
    }

    [Fact]
    public void Progress_queries_never_scan_whole_rows_of_large_tables()
    {
        using var ws = new TempWorkspace();
        string[] queries =
        [
            "SELECT COUNT(*) FROM emails e JOIN attachment_scans s ON s.email_id = e.id AND s.version = 'v' WHERE e.purged = 0 AND e.eml_path IS NOT NULL AND e.attachment_count > 0",
            "SELECT COUNT(*) FROM threads t WHERE t.analysis_status = 2 AND EXISTS (SELECT 1 FROM assessments a WHERE a.thread_id = t.id AND COALESCE(a.override_disposition, a.rule_disposition, a.ai_disposition) = 0)",
        ];
        foreach (var q in queries)
        {
            var plan = Plan(ws, q);
            Assert.DoesNotContain(plan, p => p is "SCAN emails" or "SCAN e" or "SCAN assessments" or "SCAN a" or "SCAN attachment_texts");
        }
    }

    // The statistics shown on every page: one pass per table, and only over covering indexes (sources is a handful of rows).
    [Fact]
    public void The_statistics_read_each_table_once_and_count_like_separate_queries()
    {
        using var ws = new TempWorkspace();
        Assert.Equal(0, ws.Repo.GetStats().Threads);                              // an empty workspace: zeros, not nulls
        using (var c = ws.Repo.Db.Open())
        {
            foreach (var (grp, status) in new[] { (1, 0), (1, 2), (1, 2), (2, 5), (2, 1), (3, 2), (0, 0) })
                c.Execute("INSERT INTO threads(subject, \"group\", analysis_status) VALUES('x', @grp, @status)", new { grp, status });
        }
        var s = ws.Repo.GetStats();
        Assert.Equal((7L, 3L, 4L, 1L), (s.Threads, s.ThreadsAnalyzed, s.ThreadsPending, s.ThreadsNeedingUpdate));
        Assert.Equal((3L, 2L, 1L), (s.Client, s.Project, s.Internal));

        var plan = Plan(ws, Repository.StatsSql);
        foreach (var table in new[] { "emails", "email_occurrences", "threads", "assessments" })
            Assert.Contains("COVERING INDEX", Assert.Single(plan, p => p.StartsWith("SCAN " + table + " ", StringComparison.Ordinal)
                || p.StartsWith("SEARCH " + table + " ", StringComparison.Ordinal) || p == "SCAN " + table), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Overrides_saved_together_count_like_the_final_decision()
    {
        using var ws = new TempWorkspace();
        var path = Path.Combine(ws.Root, "a.pst");
        File.WriteAllText(path, "x");
        var f = new FakeMailSourceFactory();
        f.Sources[path] = new FakeMailSource(path, new()
        {
            ["Inbox"] =
            [
                Mail.Msg("1", "Báo giá", "an@acmefirm.com", "ke.toan@abc.com.vn", T, "Gửi báo giá.", "<m1@f>"),
                Mail.Msg("2", "RE: Báo giá", "ke.toan@abc.com.vn", "an@acmefirm.com", T.AddHours(1), "Đã nhận.", "<m2@f>", "<m1@f>"),
                Mail.Msg("3", "RE: Báo giá", "an@acmefirm.com", "ke.toan@abc.com.vn", T.AddHours(2), "Cảm ơn.", "<m3@f>", "<m2@f>"),
            ],
        });
        var p = new IngestionPipeline(ws.Repo, ws.Workspace, f);
        await p.IngestAsync([path], null, null, CancellationToken.None);
        p.BuildThreads(null);
        p.Classify(null, CancellationToken.None);
        var threadId = ws.Repo.QueryThreads().Single().Id;
        ws.Repo.SaveAnalysis(threadId, "Báo giá", "[]", "fake",
            [new EmailAssessment { EmailId = 1, RetentionScore = 4, AiDisposition = Disposition.Keep, Rationale = "offer" },
             new EmailAssessment { EmailId = 2, RetentionScore = 1, AiDisposition = Disposition.Delete, Rationale = "ack" },
             new EmailAssessment { EmailId = 3, RetentionScore = 1, AiDisposition = Disposition.Delete, Rationale = "thanks" }]);

        ws.Repo.SetOverrides([(2, Disposition.Keep), (3, Disposition.Keep)]);

        var stats = ws.Repo.GetStats();
        Assert.Equal(3, stats.Keep);
        Assert.Equal(0, stats.Delete);
        var thread = ws.Repo.QueryThreads().Single();
        Assert.Equal(3, thread.KeepCount);
        Assert.Equal(2, ws.Repo.GetAuditLog().Count(a => a.Action == "override"));
    }
}
