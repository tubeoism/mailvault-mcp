using System.Diagnostics;
using System.Globalization;
using Dapper;
using MailVault.Core;
using MailVault.Core.Data;

/// <summary>
/// <c>mailvault-mcp perf</c>: times the statistics and list queries the desktop app runs on every page, against a workspace
/// database opened READ-ONLY (never migrated, never written). Used to get a baseline and to compare before/after a change.
/// <c>--copy-to file.db</c> first writes a consistent snapshot (<c>VACUUM INTO</c>) to measure a schema upgrade on a copy.
/// </summary>
internal static class PerfCommand
{
    public static int Run(Cli opts, string workspacePath)
    {
        var dbPath = opts.Get("db") ?? Path.Combine(Path.GetFullPath(workspacePath), StateDatabase.FileName);
        if (!File.Exists(dbPath)) { Console.Error.WriteLine($"No database at {dbPath}"); return 2; }
        var repeat = int.TryParse(opts.Get("repeat"), out var r) && r > 0 ? r : 3;
        var db = new StateDatabase(dbPath, busyTimeoutSeconds: 5, readOnly: true);

        if (opts.Get("copy-to") is { } copy)
        {
            var target = Path.GetFullPath(copy);
            if (File.Exists(target)) { Console.Error.WriteLine($"{target} already exists."); return 2; }
            var sw = Stopwatch.StartNew();
            using (var c = db.Open()) c.Execute("VACUUM INTO @target", new { target });
            Console.WriteLine($"Snapshot written to {target} in {sw.Elapsed.TotalSeconds:N1}s");
            return 0;
        }

        if (opts.Get("sql") is { } sql)
        {
            // Developer aid: the query plan and timing of one statement, on the read-only connection (writes fail).
            using var c = db.Open();
            foreach (var row in c.Query<(long Id, long Parent, long NotUsed, string Detail)>("EXPLAIN QUERY PLAN " + sql))
                Console.WriteLine($"  plan: {row.Detail}");
            for (var i = 0; i < repeat; i++)
            {
                var sw = Stopwatch.StartNew();
                var rows = c.Query(sql).Select(r => (IDictionary<string, object?>)r).ToList();
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  run {i + 1}: {rows.Count} rows in {sw.Elapsed.TotalMilliseconds:N0} ms"));
                if (i == 0 && opts.Get("show") is not null)
                    foreach (var row in rows.Take(20)) Console.WriteLine("    " + string.Join(" | ", row.Values));
            }
            return 0;
        }

        var repo = new Repository(db);
        var ws = new Workspace(Path.GetDirectoryName(Path.GetFullPath(dbPath)) ?? ".");
        var ops = new MailVault.Core.Agent.WorkspaceOperations(repo, ws);
        long version;
        using (var c = db.Open()) version = c.ExecuteScalar<long?>("SELECT MAX(version) FROM schema_version") ?? 0;
        Console.WriteLine($"Database: {dbPath} ({new FileInfo(dbPath).Length / 1024.0 / 1024:N0} MB, schema v{version}), repeat {repeat}");
        Console.WriteLine("First run is cold for this process (the OS file cache may still be warm).");
        Console.WriteLine();
        Console.WriteLine($"{"Operation",-34} {"first ms",10} {"best ms",10} {"last ms",10}");

        var cases = new (string Name, Action Work)[]
        {
            ("SemanticService.Configured (model)", () => MailVault.Core.Semantic.SemanticService.Configured(repo)),
            ("Repository.GetStats", () => repo.GetStats()),
            ("SemanticService.Status (no model)", () => MailVault.Core.Semantic.SemanticService.Status(repo)),
            ("SetupStatus.Compute", () => MailVault.Core.Setup.SetupStatus.Compute(repo)),
            ("DomainDiscovery.Discover", () => MailVault.Core.Classification.DomainDiscovery.Discover(repo, repo.LoadRules(), 2)),
            ("SearchEmails by domain (no words)", () => ops.SearchEmails(domain: "gmail.com")),
            ("AttachmentService.Progress", () => new MailVault.Core.Attachments.AttachmentService(repo, ws).Progress()),
            ("InsightService.Progress", () => new MailVault.Core.Knowledge.InsightService(repo).Progress()),
            ("SemanticService.Progress", () => new MailVault.Core.Semantic.SemanticService(repo, null).Progress()),
            ("Repository.GetPendingVolume", () => repo.GetPendingVolume()),
            ("Repository.QueryThreads (5000)", () => repo.QueryThreads()),
            ("ProfileService.Candidates", () => new MailVault.Core.Knowledge.ProfileService(repo).Candidates()),
            ("HoldService.List", () => new MailVault.Core.Evidence.HoldService(repo).List()),
        };
        // Search cases: --query "term1;term2" (default: one common and one rare generic word). Terms are not printed with results
        // beyond what the user typed.
        var search = new MailVault.Core.Search.SearchService(repo);
        var terms = (opts.Get("query") ?? "the;hợp đồng")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        cases =
        [
            .. cases,
            .. terms.SelectMany(t => new (string, Action)[]
            {
                ($"SearchEmails \"{t}\"", () => search.SearchEmails(t)),
                ($"SearchThreads \"{t}\"", () => search.SearchThreads(t)),
                ($"SearchAttachments \"{t}\"", () => search.SearchAttachments(t)),
                ($"SearchEmails \"{t}\" page 3", () => search.SearchEmails(t, offset: 40)),
                ($"search_emails tool \"{t}\"", () => ops.SearchEmails(text: t)),
            }),
        ];
        var failed = 0;
        foreach (var (name, work) in cases)
        {
            var times = new List<double>();
            try
            {
                for (var i = 0; i < repeat; i++)
                {
                    var sw = Stopwatch.StartNew();
                    work();
                    times.Add(sw.Elapsed.TotalMilliseconds);
                }
                var sorted = times.Order().ToList();
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{name,-34} {times[0],10:N0} {sorted[0],10:N0} {times[^1],10:N0}"));
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
            {
                failed++;
                Console.WriteLine($"{name,-34} failed: {ex.Message}");
            }
        }
        return failed == 0 ? 0 : 1;
    }
}
