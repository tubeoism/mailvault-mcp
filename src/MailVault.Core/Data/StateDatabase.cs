using Dapper;
using Microsoft.Data.Sqlite;

namespace MailVault.Core.Data;

/// <summary>Opens and migrates the crash-safe state database (<c>mailvault_state.db</c>, WAL mode).</summary>
public sealed class StateDatabase
{
    public const string FileName = "mailvault_state.db";
    public string Path { get; }
    private readonly string _connectionString;
    private readonly int _busyTimeoutMs;

    private readonly bool _readOnly;
    private readonly long _mmapBytes;

    public StateDatabase(string path, int busyTimeoutSeconds = 60, bool readOnly = false, long mmapBytes = MmapBytes)
    {
        _mmapBytes = mmapBytes;
        Path = path;
        _busyTimeoutMs = busyTimeoutSeconds * 1000;
        _readOnly = readOnly;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = true,
            DefaultTimeout = busyTimeoutSeconds,
        }.ToString();
    }

    public static StateDatabase ForWorkspace(string workspace) =>
        new(System.IO.Path.Combine(workspace, FileName));

    /// <summary>Page cache per connection (KiB, negative = size): connections are pooled, so it survives between calls.</summary>
    public const int CacheKiB = 32 * 1024;

    /// <summary>
    /// How much of the database file is read through a memory map (256 MB): a page there needs no system call and no copy.
    /// It is address space, not memory taken: the pages are the operating system's file cache. Writes still go through the WAL.
    /// </summary>
    public const long MmapBytes = 256L * 1024 * 1024;

    public SqliteConnection Open()
    {
        var ct = SqliteCancel.CurrentToken;
        ct.ThrowIfCancellationRequested();
        SqliteConnection c;
        if (ct.CanBeCanceled)
        {
            var cc = new CancellableSqliteConnection(_connectionString);
            cc.Open();
            cc.Watch(ct);
            c = cc;
        }
        else
        {
            c = new SqliteConnection(_connectionString);
            c.Open();
        }
        // A caller may cap lock waits (SqliteBusy.Limit, used for writes the user clicks in the desktop app).
        var busy = _busyTimeoutMs;
        if (SqliteBusy.CurrentLimit is { } limit && limit.TotalMilliseconds < _busyTimeoutMs)
        {
            busy = (int)limit.TotalMilliseconds;
            // Microsoft.Data.Sqlite also retries a busy statement until the command timeout: cap that too.
            c.DefaultTimeout = Math.Max(1, (int)Math.Ceiling(limit.TotalSeconds));
        }
        c.Execute($"PRAGMA busy_timeout={busy};");
        // The rest is set once per physical connection: a pooled one keeps it, and a tool call opens dozens. Keyed by the
        // native handle, so a connection the pool replaces is set up again.
        // foreign_keys, journal_size_limit, cache_size, temp_store and mmap_size belong to the connection, not to the database file.
        // journal_size_limit: after a checkpoint SQLite truncates the -wal file to at most 64 MB instead of keeping it at
        // its high-water mark (a one-off bulk update otherwise left a ~1 GB WAL that every later open had to scan).
        // cache_size: the 2 MB default made every statistics query re-read the same index pages from disk.
        if (c.Handle is { } handle && Prepared.TryGetValue(handle, out _)) return c;
        c.Execute(_readOnly
            ? $"PRAGMA cache_size=-{CacheKiB}; PRAGMA temp_store=MEMORY; PRAGMA mmap_size={_mmapBytes};"
            : $"PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON; PRAGMA journal_size_limit=67108864; PRAGMA cache_size=-{CacheKiB}; PRAGMA temp_store=MEMORY; PRAGMA mmap_size={_mmapBytes};");
        if (c.Handle is { } ready) Prepared.AddOrUpdate(ready, true);
        return c;
    }

    // Weak keys: a closed connection's entry goes away with its handle.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, object> Prepared = new();

    public void Migrate() => Migrate(Migrations.Length);

    /// <summary>
    /// Migrates to the current schema, reporting each phase (backup, migration vN) to <paramref name="progress"/> — the MCP
    /// server runs this in the background after it has answered <c>initialize</c> (<see cref="WorkspaceUpgrade"/>).
    /// </summary>
    public void Migrate(IProgress<string>? progress) => Migrate(Migrations.Length, progress);

    /// <summary>Schema version of the database (0 = new or empty); never changes the schema.</summary>
    public int SchemaVersion()
    {
        using var c = Open();
        var exists = c.ExecuteScalar<long>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='schema_version'") > 0;
        return exists ? (int)(c.ExecuteScalar<long?>("SELECT MAX(version) FROM schema_version") ?? 0) : 0;
    }

    /// <summary>Number of migrations the database still needs (0 = up to date).</summary>
    public int PendingMigrations() => Math.Max(0, Migrations.Length - SchemaVersion());

    /// <summary>Migrates up to <paramref name="target"/> (tests build databases of an older version this way).</summary>
    internal void Migrate(int target, IProgress<string>? progress = null)
    {
        using var perfScope = Diagnostics.Perf.Measure("StateDatabase.Migrate");
        target = Math.Min(target, Migrations.Length);
        var dir = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using var c = Open();
        c.Execute("CREATE TABLE IF NOT EXISTS schema_version (version INTEGER NOT NULL)");
        var current = c.ExecuteScalar<long?>("SELECT MAX(version) FROM schema_version") ?? 0;
        // An existing database is copied before its schema changes, so a failed or unwanted upgrade can be undone.
        if (current > 0 && current < target)
        {
            progress?.Report($"backing up the database before the upgrade v{current} → v{target}");
            Backup(c, $"before-v{target}");
        }
        for (int v = (int)current; v < target; v++)
        {
            // IMMEDIATE transaction + re-read: another process (a second MCP server, the desktop app) may have applied
            // this step while we were backing up; never run a migration twice.
            using var tx = c.BeginTransaction(deferred: false);
            var done = c.ExecuteScalar<long?>("SELECT MAX(version) FROM schema_version", transaction: tx) ?? 0;
            if (done > v) { tx.Commit(); continue; }
            progress?.Report($"applying schema migration v{v + 1} of {target}");
            c.Execute(Migrations[v], transaction: tx);
            c.Execute("INSERT INTO schema_version(version) VALUES (@v)", new { v = v + 1 }, tx);
            tx.Commit();
        }
        Checkpoint(c);
    }

    public const string BackupFolder = "backups";
    public const int BackupsKept = 3;

    /// <summary>
    /// Consistent copy of the database (<c>VACUUM INTO</c>, safe while other sessions read) into
    /// <c>backups/mailvault_state_&lt;reason&gt;_&lt;time&gt;.db</c> next to it. Only the newest <see cref="BackupsKept"/> are kept.
    /// </summary>
    public string Backup(string reason)
    {
        using var perfScope = Diagnostics.Perf.Measure("StateDatabase.Backup");
        using var c = Open();
        return Backup(c, reason);
    }

    private string Backup(SqliteConnection c, string reason)
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!, BackupFolder);
        Directory.CreateDirectory(dir);
        var safe = string.Concat(reason.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '-'));
        RemoveUnfinishedBackups(dir);
        // Written under a ".partial" name and renamed once complete: a copy cut short (the process was stopped mid-way)
        // never looks like a backup, so it can never push a complete one out of the newest BackupsKept.
        var (partial, target) = ReserveBackupFile(dir, $"mailvault_state_{safe}_{DateTime.Now:yyyyMMdd_HHmmss}");
        try
        {
            c.Execute("VACUUM INTO @partial", new { partial });
            File.Move(partial, target);
        }
        catch
        {
            TryDelete(partial);
            throw;
        }
        foreach (var old in new DirectoryInfo(dir).GetFiles("mailvault_state_*.db").OrderByDescending(f => f.CreationTimeUtc).Skip(BackupsKept))
        {
            try { old.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        return target;
    }

    public const string PartialSuffix = ".partial";

    /// <summary>
    /// Reserves a backup name not used yet: creates the empty <c>.partial</c> file (VACUUM INTO accepts an empty file), so two
    /// processes upgrading the same workspace in the same second never write into one file.
    /// </summary>
    private static (string Partial, string Target) ReserveBackupFile(string dir, string name)
    {
        for (var i = 1; ; i++)
        {
            var target = System.IO.Path.Combine(dir, i == 1 ? name + ".db" : $"{name}_{i}.db");
            var partial = target + PartialSuffix;
            if (File.Exists(target)) continue;
            try
            {
                using (new FileStream(partial, FileMode.CreateNew, FileAccess.Write)) { }
                return (partial, target);
            }
            catch (IOException) when (File.Exists(partial) && i < 100) { }
        }
    }

    /// <summary>Deletes copies left by a process stopped mid-backup (one still being written is open and stays).</summary>
    private static void RemoveUnfinishedBackups(string dir)
    {
        // only copies abandoned long ago: another process upgrading the same workspace may be writing its .partial right now
        var stale = DateTime.UtcNow - TimeSpan.FromHours(1);
        foreach (var f in Directory.GetFiles(dir, "mailvault_state_*" + PartialSuffix + "*"))
            if (File.GetLastWriteTimeUtc(f) < stale) TryDelete(f);
        // rollback journals left next to backups that were since rotated out
        foreach (var f in Directory.GetFiles(dir, "mailvault_state_*.db-journal"))
            if (!File.Exists(f[..^"-journal".Length])) TryDelete(f);
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>Copies the WAL into the database and truncates it (best effort: skipped while other sessions read).</summary>
    public void Checkpoint()
    {
        using var c = Open();
        Checkpoint(c);
    }

    /// <summary>
    /// Copies what it can of the WAL into the database without waiting for readers or writers (PASSIVE), so readers in
    /// other sessions scan a short WAL. Used after long background jobs; never blocks.
    /// </summary>
    public void CheckpointPassive()
    {
        try
        {
            using var c = Open();
            c.Execute("PRAGMA wal_checkpoint(PASSIVE);");
        }
        catch (SqliteException) { }
    }

    private static void Checkpoint(SqliteConnection c)
    {
        try { c.Execute("PRAGMA wal_checkpoint(TRUNCATE);"); }
        catch (SqliteException) { /* busy: another session is reading; the next open retries */ }
    }

    private static readonly string[] Migrations =
    [
        """
        CREATE TABLE sources (
            id INTEGER PRIMARY KEY,
            path TEXT NOT NULL UNIQUE,
            size_bytes INTEGER NOT NULL,
            modified_utc TEXT NOT NULL,
            status TEXT NOT NULL DEFAULT 'pending',      -- pending | running | done | failed
            total_items INTEGER NOT NULL DEFAULT 0,
            processed_items INTEGER NOT NULL DEFAULT 0,
            skipped_items INTEGER NOT NULL DEFAULT 0,
            duplicate_items INTEGER NOT NULL DEFAULT 0,
            error_items INTEGER NOT NULL DEFAULT 0,
            last_error TEXT,
            started_utc TEXT,
            finished_utc TEXT
        );
        CREATE TABLE source_folders (
            source_id INTEGER NOT NULL REFERENCES sources(id),
            folder_path TEXT NOT NULL,
            status TEXT NOT NULL,                         -- done
            item_count INTEGER NOT NULL,
            PRIMARY KEY (source_id, folder_path)
        );
        CREATE TABLE emails (
            id INTEGER PRIMARY KEY,
            content_hash TEXT NOT NULL UNIQUE,
            message_id TEXT,
            in_reply_to TEXT,
            "references" TEXT,
            conversation_topic TEXT,
            conversation_root TEXT,
            sender_name TEXT,
            sender_address TEXT,
            to_list TEXT NOT NULL DEFAULT '',
            cc_list TEXT NOT NULL DEFAULT '',
            bcc_list TEXT NOT NULL DEFAULT '',
            subject TEXT NOT NULL DEFAULT '',
            normalized_subject TEXT NOT NULL DEFAULT '',
            sent_utc TEXT,
            folder_path TEXT NOT NULL DEFAULT '',
            attachment_names TEXT NOT NULL DEFAULT '',
            attachment_count INTEGER NOT NULL DEFAULT 0,
            body_text TEXT NOT NULL DEFAULT '',
            body_delta TEXT NOT NULL DEFAULT '',
            eml_path TEXT,
            thread_id INTEGER,
            purged INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX ix_emails_thread ON emails(thread_id);
        CREATE INDEX ix_emails_msgid ON emails(message_id);
        CREATE TABLE email_occurrences (
            email_id INTEGER NOT NULL REFERENCES emails(id),
            source_id INTEGER NOT NULL REFERENCES sources(id),
            source_key TEXT NOT NULL,
            folder_path TEXT NOT NULL,
            PRIMARY KEY (source_id, source_key)
        );
        CREATE INDEX ix_occ_email ON email_occurrences(email_id);
        CREATE TABLE threads (
            id INTEGER PRIMARY KEY,
            subject TEXT NOT NULL DEFAULT '',
            first_sent_utc TEXT,
            last_sent_utc TEXT,
            email_count INTEGER NOT NULL DEFAULT 0,
            "group" INTEGER NOT NULL DEFAULT 0,
            client_name TEXT,
            project_name TEXT,
            internal_topic TEXT,
            analysis_status INTEGER NOT NULL DEFAULT 0,
            lease_until_utc TEXT,
            lease_owner TEXT,
            problem_context TEXT,
            professional_exchange_json TEXT,
            analysis_model TEXT,
            analysis_error TEXT,
            input_tokens INTEGER,
            output_tokens INTEGER,
            analyzed_utc TEXT
        );
        CREATE INDEX ix_threads_status ON threads(analysis_status);
        CREATE TABLE assessments (
            email_id INTEGER PRIMARY KEY REFERENCES emails(id),
            thread_id INTEGER NOT NULL,
            retention_score INTEGER NOT NULL,
            ai_disposition INTEGER NOT NULL,
            rationale TEXT NOT NULL DEFAULT '',
            override_disposition INTEGER,
            override_utc TEXT
        );
        CREATE INDEX ix_assess_thread ON assessments(thread_id);
        CREATE TABLE internal_domains (id INTEGER PRIMARY KEY, domain TEXT NOT NULL);
        CREATE TABLE client_domains (id INTEGER PRIMARY KEY, domain TEXT NOT NULL, client_name TEXT NOT NULL);
        CREATE TABLE project_rules (id INTEGER PRIMARY KEY, project_name TEXT NOT NULL, pattern TEXT NOT NULL,
                                    is_regex INTEGER NOT NULL DEFAULT 0, client_name TEXT);
        CREATE TABLE internal_topics (id INTEGER PRIMARY KEY, topic TEXT NOT NULL, keywords TEXT NOT NULL DEFAULT '',
                                      folder_keywords TEXT NOT NULL DEFAULT '');
        CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT);
        """,
        """
        CREATE TABLE neutral_participants (id INTEGER PRIMARY KEY, pattern TEXT NOT NULL, note TEXT);
        """,
        // v3: statistics must not read email bodies. text_len holds LENGTH(body_delta)+LENGTH(subject); the covering index
        // (purged, thread_id, text_len) answers email counts and the AI cost estimate without touching the 1 GB+ table.
        """
        ALTER TABLE emails ADD COLUMN text_len INTEGER NOT NULL DEFAULT 0;
        UPDATE emails SET text_len = LENGTH(body_delta) + LENGTH(subject);
        CREATE INDEX ix_emails_stats ON emails(purged, thread_id, text_len);
        """,
        // v4: reconciliation with the source. Every item of a PST folder must end up as an occurrence (email), a skip
        // (non-email item) or an open issue — nothing is dropped silently. A folder is 'done' only when it has no issue.
        """
        ALTER TABLE source_folders ADD COLUMN pst_item_count INTEGER NOT NULL DEFAULT -1;
        ALTER TABLE source_folders ADD COLUMN last_scan_utc TEXT;
        CREATE TABLE source_skips (
            source_id INTEGER NOT NULL REFERENCES sources(id),
            source_key TEXT NOT NULL,
            folder_path TEXT NOT NULL,
            message_class TEXT,
            PRIMARY KEY (source_id, source_key)
        );
        CREATE INDEX ix_skips_folder ON source_skips(source_id, folder_path);
        CREATE TABLE ingest_issues (
            id INTEGER PRIMARY KEY,
            source_id INTEGER NOT NULL REFERENCES sources(id),
            folder_path TEXT NOT NULL,
            source_key TEXT NOT NULL,
            kind TEXT NOT NULL CHECK (kind IN ('folder','message','eml')),
            message TEXT NOT NULL DEFAULT '',
            attempts INTEGER NOT NULL DEFAULT 1,
            first_utc TEXT NOT NULL,
            last_utc TEXT NOT NULL,
            resolved_utc TEXT,
            UNIQUE (source_id, folder_path, source_key, kind)
        );
        CREATE INDEX ix_issues_open ON ingest_issues(source_id, folder_path) WHERE resolved_utc IS NULL;
        CREATE INDEX ix_occ_folder ON email_occurrences(source_id, folder_path);
        -- Folders marked 'done' by earlier versions may hide a folder-level read failure (it was counted as one error).
        UPDATE source_folders SET status='stale'
          WHERE source_id IN (SELECT id FROM sources WHERE error_items > 0 OR status <> 'done');
        UPDATE sources SET status='pending' WHERE status='done' AND error_items > 0;
        """,
        // v5: incremental analysis and provenance. Thread ids stay stable across rebuilds (thread_merges records ids that
        // were folded into another thread); assessments record where they came from (AI or kept-by-default) and with
        // which model/prompt; threads record the prompt version, whether content was truncated and how many emails the
        // last analysis covered.
        """
        ALTER TABLE threads ADD COLUMN prompt_version TEXT;
        ALTER TABLE threads ADD COLUMN truncated INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE threads ADD COLUMN analyzed_email_count INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE assessments ADD COLUMN source TEXT NOT NULL DEFAULT 'ai';
        ALTER TABLE assessments ADD COLUMN model TEXT;
        ALTER TABLE assessments ADD COLUMN prompt_version TEXT;
        ALTER TABLE assessments ADD COLUMN assessed_utc TEXT;
        UPDATE assessments SET source='default_missing'
          WHERE rationale LIKE 'Không được AI đánh giá%';
        UPDATE threads SET analyzed_email_count=email_count WHERE analysis_status=2;
        CREATE TABLE thread_merges (
            old_id INTEGER PRIMARY KEY,
            new_id INTEGER NOT NULL,
            merged_utc TEXT NOT NULL
        );
        CREATE INDEX ix_threads_group_status ON threads("group", analysis_status);
        """,
        // v6: audit trail of decisions (manual overrides, purge, rule changes…) and no duplicate rules.
        """
        CREATE TABLE audit_log (
            id INTEGER PRIMARY KEY,
            at_utc TEXT NOT NULL,
            actor TEXT NOT NULL,
            action TEXT NOT NULL,
            entity TEXT NOT NULL DEFAULT '',
            entity_id TEXT NOT NULL DEFAULT '',
            detail TEXT NOT NULL DEFAULT ''
        );
        CREATE INDEX ix_audit_at ON audit_log(at_utc);
        DELETE FROM internal_domains WHERE id NOT IN (SELECT MIN(id) FROM internal_domains GROUP BY LOWER(TRIM(domain)));
        DELETE FROM client_domains WHERE id NOT IN (SELECT MIN(id) FROM client_domains GROUP BY LOWER(TRIM(domain)));
        DELETE FROM neutral_participants WHERE id NOT IN (SELECT MIN(id) FROM neutral_participants GROUP BY LOWER(TRIM(pattern)));
        DELETE FROM project_rules WHERE id NOT IN (SELECT MIN(id) FROM project_rules GROUP BY LOWER(TRIM(project_name)), pattern);
        DELETE FROM internal_topics WHERE id NOT IN (SELECT MIN(id) FROM internal_topics GROUP BY LOWER(TRIM(topic)));
        CREATE UNIQUE INDEX ux_internal_domains ON internal_domains(LOWER(TRIM(domain)));
        CREATE UNIQUE INDEX ux_client_domains ON client_domains(LOWER(TRIM(domain)));
        CREATE UNIQUE INDEX ux_neutral ON neutral_participants(LOWER(TRIM(pattern)));
        CREATE UNIQUE INDEX ux_project_rules ON project_rules(LOWER(TRIM(project_name)), pattern);
        CREATE UNIQUE INDEX ux_internal_topics ON internal_topics(LOWER(TRIM(topic)));
        """,
        // v7: engagements. Projects have a kind (internal / recurring client work / one-off engagement), a period and
        // parties that count only for that project; threads can be classified by hand (the rules never override it).
        """
        ALTER TABLE project_rules ADD COLUMN kind TEXT NOT NULL DEFAULT 'internal';
        ALTER TABLE project_rules ADD COLUMN start_utc TEXT;
        ALTER TABLE project_rules ADD COLUMN end_utc TEXT;
        ALTER TABLE project_rules ADD COLUMN note TEXT;
        UPDATE project_rules SET kind='recurring' WHERE client_name IS NOT NULL AND TRIM(client_name) <> '';
        CREATE TABLE project_parties (
            id INTEGER PRIMARY KEY,
            project_id INTEGER NOT NULL REFERENCES project_rules(id) ON DELETE CASCADE,
            pattern TEXT NOT NULL,
            role TEXT NOT NULL DEFAULT 'other',
            name TEXT
        );
        CREATE UNIQUE INDEX ux_project_parties ON project_parties(project_id, LOWER(TRIM(pattern)));
        ALTER TABLE threads ADD COLUMN project_kind TEXT;
        ALTER TABLE threads ADD COLUMN class_override_group INTEGER;
        ALTER TABLE threads ADD COLUMN class_override_client TEXT;
        ALTER TABLE threads ADD COLUMN class_override_project TEXT;
        ALTER TABLE threads ADD COLUMN class_override_topic TEXT;
        ALTER TABLE threads ADD COLUMN class_override_note TEXT;
        ALTER TABLE threads ADD COLUMN class_override_utc TEXT;
        UPDATE threads SET project_kind = CASE WHEN "group"=1 AND project_name IS NOT NULL THEN 'recurring'
                                               WHEN "group"=2 THEN 'internal' END;
        """,
        // v8: full-text search (FTS5, external content: the text stays in emails/threads; diacritics folded so Vietnamese
        // can be typed without accents). Triggers keep the index in step from now on; rows that existed before this
        // version are indexed once by SearchIndex.Rebuild (a background job), recorded in the search.index setting.
        """
        CREATE VIRTUAL TABLE email_fts USING fts5(
            subject, body_delta, sender_name, sender_address, to_list, cc_list, attachment_names,
            content='emails', content_rowid='id', tokenize='unicode61 remove_diacritics 2');
        CREATE TRIGGER email_fts_ai AFTER INSERT ON emails BEGIN
            INSERT INTO email_fts(rowid, subject, body_delta, sender_name, sender_address, to_list, cc_list, attachment_names)
            VALUES (new.id, new.subject, new.body_delta, new.sender_name, new.sender_address, new.to_list, new.cc_list, new.attachment_names);
        END;
        CREATE TRIGGER email_fts_ad AFTER DELETE ON emails BEGIN
            INSERT INTO email_fts(email_fts, rowid, subject, body_delta, sender_name, sender_address, to_list, cc_list, attachment_names)
            VALUES ('delete', old.id, old.subject, old.body_delta, old.sender_name, old.sender_address, old.to_list, old.cc_list, old.attachment_names);
        END;
        CREATE TRIGGER email_fts_au AFTER UPDATE OF subject, body_delta, sender_name, sender_address, to_list, cc_list, attachment_names ON emails
        WHEN old.subject IS NOT new.subject OR old.body_delta IS NOT new.body_delta OR old.sender_name IS NOT new.sender_name
          OR old.sender_address IS NOT new.sender_address OR old.to_list IS NOT new.to_list OR old.cc_list IS NOT new.cc_list
          OR old.attachment_names IS NOT new.attachment_names
        BEGIN
            INSERT INTO email_fts(email_fts, rowid, subject, body_delta, sender_name, sender_address, to_list, cc_list, attachment_names)
            VALUES ('delete', old.id, old.subject, old.body_delta, old.sender_name, old.sender_address, old.to_list, old.cc_list, old.attachment_names);
            INSERT INTO email_fts(rowid, subject, body_delta, sender_name, sender_address, to_list, cc_list, attachment_names)
            VALUES (new.id, new.subject, new.body_delta, new.sender_name, new.sender_address, new.to_list, new.cc_list, new.attachment_names);
        END;

        CREATE VIRTUAL TABLE thread_fts USING fts5(
            subject, problem_context, professional_exchange_json, client_name, project_name, internal_topic,
            content='threads', content_rowid='id', tokenize='unicode61 remove_diacritics 2');
        CREATE TRIGGER thread_fts_ai AFTER INSERT ON threads BEGIN
            INSERT INTO thread_fts(rowid, subject, problem_context, professional_exchange_json, client_name, project_name, internal_topic)
            VALUES (new.id, new.subject, new.problem_context, new.professional_exchange_json, new.client_name, new.project_name, new.internal_topic);
        END;
        CREATE TRIGGER thread_fts_ad AFTER DELETE ON threads BEGIN
            INSERT INTO thread_fts(thread_fts, rowid, subject, problem_context, professional_exchange_json, client_name, project_name, internal_topic)
            VALUES ('delete', old.id, old.subject, old.problem_context, old.professional_exchange_json, old.client_name, old.project_name, old.internal_topic);
        END;
        CREATE TRIGGER thread_fts_au AFTER UPDATE OF subject, problem_context, professional_exchange_json, client_name, project_name, internal_topic ON threads
        WHEN old.subject IS NOT new.subject OR old.problem_context IS NOT new.problem_context
          OR old.professional_exchange_json IS NOT new.professional_exchange_json OR old.client_name IS NOT new.client_name
          OR old.project_name IS NOT new.project_name OR old.internal_topic IS NOT new.internal_topic
        BEGIN
            INSERT INTO thread_fts(thread_fts, rowid, subject, problem_context, professional_exchange_json, client_name, project_name, internal_topic)
            VALUES ('delete', old.id, old.subject, old.problem_context, old.professional_exchange_json, old.client_name, old.project_name, old.internal_topic);
            INSERT INTO thread_fts(rowid, subject, problem_context, professional_exchange_json, client_name, project_name, internal_topic)
            VALUES (new.id, new.subject, new.problem_context, new.professional_exchange_json, new.client_name, new.project_name, new.internal_topic);
        END;
        -- An empty workspace is complete as soon as the triggers exist.
        INSERT INTO settings(key, value) SELECT 'search.index', '1' WHERE NOT EXISTS (SELECT 1 FROM emails) AND NOT EXISTS (SELECT 1 FROM threads)
            ON CONFLICT(key) DO UPDATE SET value=excluded.value;
        """,
        // v9: evidence. Byte fingerprint (SHA-256) of every stored .eml, recorded when it is written (older ones by the
        // fingerprint job), and legal holds: emails in an open hold can never be purged.
        """
        ALTER TABLE emails ADD COLUMN eml_sha256 TEXT;
        ALTER TABLE emails ADD COLUMN eml_size INTEGER;
        ALTER TABLE emails ADD COLUMN eml_hashed_utc TEXT;
        CREATE TABLE holds (
            id INTEGER PRIMARY KEY,
            name TEXT NOT NULL,
            matter TEXT,
            reason TEXT,
            created_by TEXT NOT NULL,
            created_utc TEXT NOT NULL,
            released_utc TEXT,
            released_by TEXT,
            release_reason TEXT
        );
        CREATE UNIQUE INDEX ux_holds_name ON holds(LOWER(TRIM(name)));
        CREATE TABLE hold_items (
            id INTEGER PRIMARY KEY,
            hold_id INTEGER NOT NULL REFERENCES holds(id) ON DELETE CASCADE,
            kind TEXT NOT NULL CHECK (kind IN ('email','thread')),
            email_id INTEGER,
            thread_id INTEGER,
            added_by TEXT NOT NULL,
            added_utc TEXT NOT NULL,
            note TEXT
        );
        CREATE UNIQUE INDEX ux_hold_items ON hold_items(hold_id, kind, COALESCE(email_id, thread_id));
        CREATE INDEX ix_hold_items_email ON hold_items(email_id);
        CREATE INDEX ix_hold_items_thread ON hold_items(thread_id);
        """,
        // v10: knowledge. Service lines (the firm's practice areas) and which threads belong to them; a second AI pass
        // per thread ("insight": issue, approach, outcome, topics, cited facts) searchable through insight_fts; and
        // profiles of a client / project / service line written by the AI from those insights, with their history.
        """
        CREATE TABLE service_lines (
            id INTEGER PRIMARY KEY,
            name TEXT NOT NULL,
            keywords TEXT NOT NULL DEFAULT '',
            folder_keywords TEXT NOT NULL DEFAULT '',
            note TEXT
        );
        CREATE UNIQUE INDEX ux_service_lines ON service_lines(LOWER(TRIM(name)));
        CREATE TABLE thread_service_lines (
            thread_id INTEGER NOT NULL,
            service_line TEXT NOT NULL,
            source TEXT NOT NULL CHECK (source IN ('rule','ai','manual')),
            PRIMARY KEY (thread_id, service_line, source)
        );
        CREATE INDEX ix_tsl_line ON thread_service_lines(service_line COLLATE NOCASE);

        ALTER TABLE threads ADD COLUMN insight_status INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE threads ADD COLUMN insight_lease_until TEXT;
        ALTER TABLE threads ADD COLUMN insight_lease_owner TEXT;
        CREATE TABLE thread_insights (
            thread_id INTEGER PRIMARY KEY,
            issue TEXT NOT NULL,
            approach TEXT,
            outcome TEXT,
            topics TEXT NOT NULL DEFAULT '',
            facts TEXT NOT NULL DEFAULT '',
            version TEXT NOT NULL,
            model TEXT,
            insight_utc TEXT NOT NULL
        );
        CREATE TABLE thread_topics (
            thread_id INTEGER NOT NULL,
            topic TEXT NOT NULL,
            PRIMARY KEY (thread_id, topic)
        );
        CREATE INDEX ix_topics_topic ON thread_topics(topic COLLATE NOCASE);
        CREATE TABLE thread_facts (
            id INTEGER PRIMARY KEY,
            thread_id INTEGER NOT NULL,
            kind TEXT NOT NULL,
            text TEXT NOT NULL,
            fact_date TEXT,
            actor TEXT,
            email_id INTEGER NOT NULL
        );
        CREATE INDEX ix_facts_thread ON thread_facts(thread_id);
        CREATE VIRTUAL TABLE insight_fts USING fts5(
            issue, approach, outcome, topics, facts,
            content='thread_insights', content_rowid='thread_id', tokenize='unicode61 remove_diacritics 2');
        CREATE TRIGGER insight_fts_ai AFTER INSERT ON thread_insights BEGIN
            INSERT INTO insight_fts(rowid, issue, approach, outcome, topics, facts)
            VALUES (new.thread_id, new.issue, new.approach, new.outcome, new.topics, new.facts);
        END;
        CREATE TRIGGER insight_fts_ad AFTER DELETE ON thread_insights BEGIN
            INSERT INTO insight_fts(insight_fts, rowid, issue, approach, outcome, topics, facts)
            VALUES ('delete', old.thread_id, old.issue, old.approach, old.outcome, old.topics, old.facts);
        END;
        CREATE TRIGGER insight_fts_au AFTER UPDATE ON thread_insights BEGIN
            INSERT INTO insight_fts(insight_fts, rowid, issue, approach, outcome, topics, facts)
            VALUES ('delete', old.thread_id, old.issue, old.approach, old.outcome, old.topics, old.facts);
            INSERT INTO insight_fts(rowid, issue, approach, outcome, topics, facts)
            VALUES (new.thread_id, new.issue, new.approach, new.outcome, new.topics, new.facts);
        END;

        CREATE TABLE profiles (
            id INTEGER PRIMARY KEY,
            kind TEXT NOT NULL CHECK (kind IN ('client','project','service_line')),
            name TEXT NOT NULL,
            version INTEGER NOT NULL,
            generated_utc TEXT NOT NULL,
            model TEXT,
            scope_threads INTEGER NOT NULL DEFAULT 0
        );
        CREATE UNIQUE INDEX ux_profiles ON profiles(kind, LOWER(TRIM(name)));
        CREATE TABLE profile_sections (
            profile_id INTEGER NOT NULL REFERENCES profiles(id) ON DELETE CASCADE,
            section TEXT NOT NULL,
            ord INTEGER NOT NULL,
            markdown TEXT NOT NULL,
            PRIMARY KEY (profile_id, section)
        );
        CREATE TABLE profile_versions (
            id INTEGER PRIMARY KEY,
            profile_id INTEGER NOT NULL REFERENCES profiles(id) ON DELETE CASCADE,
            version INTEGER NOT NULL,
            generated_utc TEXT NOT NULL,
            model TEXT,
            content_json TEXT NOT NULL
        );
        """,
        // v11: attachment text. The text of each distinct attachment (by SHA-256 of its bytes, so a file sent many times is
        // read and indexed once) for full-text search (attachment_fts) and the AI; which attachments each email holds; and
        // which emails were scanned with which extractor version.
        """
        CREATE TABLE attachment_texts (
            id INTEGER PRIMARY KEY,
            sha256 TEXT NOT NULL UNIQUE,
            status TEXT NOT NULL,
            error TEXT,
            text TEXT NOT NULL DEFAULT '',
            chars INTEGER NOT NULL DEFAULT 0,
            extractor TEXT NOT NULL,
            extracted_utc TEXT NOT NULL
        );
        CREATE TABLE attachments (
            id INTEGER PRIMARY KEY,
            email_id INTEGER NOT NULL,
            ordinal INTEGER NOT NULL,
            file_name TEXT NOT NULL,
            content_type TEXT,
            size INTEGER NOT NULL,
            text_id INTEGER REFERENCES attachment_texts(id),
            UNIQUE (email_id, ordinal)
        );
        CREATE INDEX ix_attachments_text ON attachments(text_id);
        CREATE TABLE attachment_scans (
            email_id INTEGER PRIMARY KEY,
            version TEXT NOT NULL,
            scanned_utc TEXT NOT NULL,
            attachments INTEGER NOT NULL,
            error TEXT
        );
        CREATE VIRTUAL TABLE attachment_fts USING fts5(
            text, content='attachment_texts', content_rowid='id', tokenize='unicode61 remove_diacritics 2');
        CREATE TRIGGER attachment_fts_ai AFTER INSERT ON attachment_texts BEGIN
            INSERT INTO attachment_fts(rowid, text) VALUES (new.id, new.text);
        END;
        CREATE TRIGGER attachment_fts_ad AFTER DELETE ON attachment_texts BEGIN
            INSERT INTO attachment_fts(attachment_fts, rowid, text) VALUES ('delete', old.id, old.text);
        END;
        CREATE TRIGGER attachment_fts_au AFTER UPDATE OF text ON attachment_texts BEGIN
            INSERT INTO attachment_fts(attachment_fts, rowid, text) VALUES ('delete', old.id, old.text);
            INSERT INTO attachment_fts(rowid, text) VALUES (new.id, new.text);
        END;
        """,
        // v12: semantic search. One vector per thread (subject + AI summary/insight, or its first emails) from a local
        // embedding model, 8-bit quantised; content_hash tells when the thread text changed and needs a new vector.
        """
        CREATE TABLE embeddings (
            id INTEGER PRIMARY KEY,
            kind TEXT NOT NULL,
            ref_id INTEGER NOT NULL,
            model TEXT NOT NULL,
            content_hash TEXT NOT NULL,
            dim INTEGER NOT NULL,
            scale REAL NOT NULL,
            vector BLOB NOT NULL,
            created_utc TEXT NOT NULL,
            UNIQUE (kind, ref_id, model)
        );
        """,
        // v13: retention rules set by the archive owner ("always keep" / "always delete" by group, client, project, sender,
        // subject or attachments). The rule decision sits between the manual override and the AI score:
        // final = COALESCE(override_disposition, rule_disposition, ai_disposition).
        """
        CREATE TABLE retention_rules (
            id INTEGER PRIMARY KEY,
            action INTEGER NOT NULL CHECK (action IN (0, 1)),
            kind TEXT NOT NULL CHECK (kind IN ('group','client','project','sender','subject','attachment')),
            value TEXT NOT NULL DEFAULT '',
            note TEXT,
            created_utc TEXT NOT NULL
        );
        ALTER TABLE assessments ADD COLUMN rule_disposition INTEGER;
        ALTER TABLE assessments ADD COLUMN rule_id INTEGER;
        """,
        // v14: covering indexes for the statistics every page shows. Without them each count read whole rows: the
        // attachment text table (extracted text), emails (eml_path sits after body_text, so overflow pages too) and
        // assessments (rationale). On a 2 GB workspace the setup status took minutes while a job evicted the file cache.
        // The disposition expression must match COALESCE(override_disposition, rule_disposition, ai_disposition) exactly.
        """
        CREATE INDEX ix_assess_disp ON assessments(thread_id, COALESCE(override_disposition, rule_disposition, ai_disposition), retention_score);
        CREATE INDEX ix_emails_attach ON emails(purged, attachment_count, eml_path);
        CREATE INDEX ix_att_texts_status ON attachment_texts(status);
        CREATE INDEX ix_threads_client ON threads(client_name COLLATE NOCASE, last_sent_utc);
        CREATE INDEX ix_threads_project ON threads(project_name COLLATE NOCASE, last_sent_utc);
        """,
        // v15: covering indexes for full-text search. A search joins every match to emails (purged, thread_id sit after
        // body_text, so each lookup walked the body's overflow pages: 33 s cold for a common word against 4 ms for the FTS
        // match itself), to assessments (dispositions after rationale) and from attachment texts to attachments. Keyed by the
        // row id so a join reads only the index. The disposition expression must match COALESCE(override, rule, ai) exactly.
        """
        CREATE INDEX ix_emails_search ON emails(id, purged, thread_id, sent_utc, attachment_count);
        CREATE INDEX ix_assess_search ON assessments(email_id, COALESCE(override_disposition, rule_disposition, ai_disposition), retention_score);
        CREATE INDEX ix_attachments_search ON attachments(text_id, email_id);
        """,
        // v16: the planner does not treat the disposition expression index as covering (it still read each assessments
        // row); an index on the raw columns is covering for COALESCE(override, rule, ai) and the score.
        """
        DROP INDEX IF EXISTS ix_assess_search;
        CREATE INDEX ix_assess_search_cols ON assessments(email_id, override_disposition, rule_disposition, ai_disposition, retention_score);
        """,
        // v17: covering index for the people on each email. Domain discovery (list_domains), the domain filter of thread
        // look-ups and email look-ups without a text query read only headers; without it each read walked every body
        // (purged and thread_id sit after body_text): list_domains took over a minute on an 84k-email workspace.
        """
        CREATE INDEX ix_emails_people ON emails(purged, thread_id, sent_utc, sender_name, sender_address, to_list, cc_list, bcc_list, subject, normalized_subject);
        """,
        // v18: unattended runs (a scheduled task of the AI tool following the mailvault-start skill). One row per run: what
        // it did, the AI tool's usage before and after (as the tool reported it, JSON) and why it stopped, so later runs can
        // estimate how much of the usage window a thread costs.
        """
        CREATE TABLE autorun_runs (
            id INTEGER PRIMARY KEY,
            started_utc TEXT NOT NULL,
            finished_utc TEXT,
            channel TEXT NOT NULL DEFAULT '',
            tasks TEXT NOT NULL DEFAULT '',
            threads_done INTEGER NOT NULL DEFAULT 0,
            emails_done INTEGER NOT NULL DEFAULT 0,
            insights_done INTEGER NOT NULL DEFAULT 0,
            usage_before TEXT,
            usage_after TEXT,
            window_percent_before REAL,
            window_percent_after REAL,
            stop_reason TEXT,
            note TEXT
        );
        CREATE INDEX ix_autorun_started ON autorun_runs(started_utc);
        """,
        // v19: a thread an agent hands back (release_threads: too long, failed, out of its scope) waits before it is offered
        // again, longer after each release, so the next claim does not get the same thread straight back. Deferred threads
        // are still offered once nothing else is left. Rule-decided assessments (source 'rule', score 0) are found by source.
        """
        ALTER TABLE threads ADD COLUMN claim_deferred_until_utc TEXT;
        ALTER TABLE threads ADD COLUMN claim_releases INTEGER NOT NULL DEFAULT 0;
        CREATE INDEX ix_assess_source ON assessments(source, thread_id);
        """,
        // v20 (audit 2026-12): facts are looked up by the email they cite; a retention rule exists once per (action, kind,
        // value) — duplicates are merged into the oldest; the insight index is rewritten only when an indexed column changes
        // (as for emails and threads); rule dates use the store's date format; the never-written Failed state (3) is gone.
        // Foreign keys are not added to existing tables (SQLite would need every large table rebuilt): thread-keyed data is
        // kept consistent by Repository.ApplyThreads and checked by verify (thread_data_orphan).
        """
        CREATE INDEX IF NOT EXISTS ix_facts_email ON thread_facts(email_id);
        UPDATE assessments SET rule_id = (SELECT MIN(k.id) FROM retention_rules r JOIN retention_rules k
              ON k.action = r.action AND k.kind = r.kind AND lower(k.value) = lower(r.value) WHERE r.id = assessments.rule_id)
          WHERE rule_id IS NOT NULL;
        DELETE FROM retention_rules WHERE id NOT IN
          (SELECT MIN(id) FROM retention_rules GROUP BY action, kind, lower(value));
        CREATE UNIQUE INDEX ux_retention_rules ON retention_rules(action, kind, lower(value));
        UPDATE retention_rules SET created_utc = replace(substr(created_utc, 1, 23), 'T', ' ')
          WHERE created_utc LIKE '____-__-__T%';
        DROP TRIGGER insight_fts_au;
        CREATE TRIGGER insight_fts_au AFTER UPDATE OF issue, approach, outcome, topics, facts ON thread_insights
        WHEN old.issue IS NOT new.issue OR old.approach IS NOT new.approach OR old.outcome IS NOT new.outcome
          OR old.topics IS NOT new.topics OR old.facts IS NOT new.facts
        BEGIN
            INSERT INTO insight_fts(insight_fts, rowid, issue, approach, outcome, topics, facts)
            VALUES ('delete', old.thread_id, old.issue, old.approach, old.outcome, old.topics, old.facts);
            INSERT INTO insight_fts(rowid, issue, approach, outcome, topics, facts)
            VALUES (new.thread_id, new.issue, new.approach, new.outcome, new.topics, new.facts);
        END;
        UPDATE threads SET analysis_status = CASE WHEN problem_context IS NOT NULL THEN 5 ELSE 0 END, analysis_error = NULL
          WHERE analysis_status = 3;
        UPDATE threads SET insight_status = 0 WHERE insight_status = 3;
        """,
        // v21: insight progress (overview, setup status, every claim) read each analysed thread's row and each insight's row
        // to learn a status, a version and a date that come after the long texts: covering indexes hold just those. A thread
        // handed back by release_insights waits like one handed back by release_threads (v19). The attachment index is
        // rewritten only when the text changes (as for emails, threads and insights).
        """
        CREATE INDEX ix_threads_insight ON threads(analysis_status, analyzed_utc, insight_status, insight_lease_until);
        CREATE INDEX ix_insights_version ON thread_insights(thread_id, version, insight_utc);
        ALTER TABLE threads ADD COLUMN insight_deferred_until_utc TEXT;
        ALTER TABLE threads ADD COLUMN insight_releases INTEGER NOT NULL DEFAULT 0;
        DROP TRIGGER attachment_fts_au;
        CREATE TRIGGER attachment_fts_au AFTER UPDATE OF text ON attachment_texts WHEN old.text IS NOT new.text BEGIN
            INSERT INTO attachment_fts(attachment_fts, rowid, text) VALUES ('delete', old.id, old.text);
            INSERT INTO attachment_fts(rowid, text) VALUES (new.id, new.text);
        END;
        """,
    ];
}
