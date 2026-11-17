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

    public StateDatabase(string path, int busyTimeoutSeconds = 60)
    {
        Path = path;
        _busyTimeoutMs = busyTimeoutSeconds * 1000;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = true,
            DefaultTimeout = busyTimeoutSeconds,
        }.ToString();
    }

    public static StateDatabase ForWorkspace(string workspace) =>
        new(System.IO.Path.Combine(workspace, FileName));

    public SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        // journal_size_limit: after a checkpoint SQLite truncates the -wal file to at most 64 MB instead of keeping it at
        // its high-water mark (a one-off bulk update otherwise left a ~1 GB WAL that every later open had to scan).
        c.Execute($"PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout={_busyTimeoutMs}; PRAGMA journal_size_limit=67108864;");
        return c;
    }

    public void Migrate()
    {
        var dir = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using var c = Open();
        c.Execute("CREATE TABLE IF NOT EXISTS schema_version (version INTEGER NOT NULL)");
        var current = c.ExecuteScalar<long?>("SELECT MAX(version) FROM schema_version") ?? 0;
        for (int v = (int)current; v < Migrations.Length; v++)
        {
            using var tx = c.BeginTransaction();
            c.Execute(Migrations[v], transaction: tx);
            c.Execute("INSERT INTO schema_version(version) VALUES (@v)", new { v = v + 1 }, tx);
            tx.Commit();
        }
        Checkpoint(c);
    }

    /// <summary>Copies the WAL into the database and truncates it (best effort: skipped while other sessions read).</summary>
    public void Checkpoint()
    {
        using var c = Open();
        Checkpoint(c);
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
    ];
}
