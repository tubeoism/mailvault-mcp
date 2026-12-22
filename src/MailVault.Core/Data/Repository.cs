using System.Data;
using Dapper;
using Microsoft.Data.Sqlite;
using MailVault.Core.Domain;

namespace MailVault.Core.Data;

public sealed class SourceInfo
{
    public long Id { get; set; }
    public string Path { get; set; } = "";
    public long SizeBytes { get; set; }
    public DateTime ModifiedUtc { get; set; }
    public string Status { get; set; } = "";
    public long TotalItems { get; set; }
    public long ProcessedItems { get; set; }
    public long SkippedItems { get; set; }
    public long DuplicateItems { get; set; }
    public long ErrorItems { get; set; }
    public string? LastError { get; set; }
    /// <summary>File size in GB (for display).</summary>
    public double SizeGb => SizeBytes / 1_073_741_824.0;
}

/// <summary>Something read from a source that is not (yet) stored: a folder or message that failed, or a missing .eml.</summary>
public sealed class IngestIssue
{
    public long Id { get; set; }
    public long SourceId { get; set; }
    public string SourcePath { get; set; } = "";
    public string FolderPath { get; set; } = "";
    public string SourceKey { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Message { get; set; } = "";
    public int Attempts { get; set; }
    public DateTime FirstUtc { get; set; }
    public DateTime LastUtc { get; set; }
}

public sealed class PipelineStats
{
    public long Sources { get; set; }
    public long SourcesDone { get; set; }
    public long Emails { get; set; }
    public long Occurrences { get; set; }
    public long Duplicates { get; set; }
    public long Skipped { get; set; }
    public long Errors { get; set; }
    public long Threads { get; set; }
    public long ThreadsAnalyzed { get; set; }
    public long ThreadsPending { get; set; }
    /// <summary>Analysed threads that gained emails; only the new emails are sent to the AI.</summary>
    public long ThreadsNeedingUpdate { get; set; }
    public long Keep { get; set; }
    public long Delete { get; set; }
    public long Client { get; set; }
    public long Project { get; set; }
    public long Internal { get; set; }
}

public sealed class ThreadListItem
{
    public long Id { get; set; }
    public string Subject { get; set; } = "";
    public ThreadGroup Group { get; set; }
    public string EntityName { get; set; } = "";
    public DateTime? FirstSentUtc { get; set; }
    public DateTime? LastSentUtc { get; set; }
    public int EmailCount { get; set; }
    public AnalysisStatus AnalysisStatus { get; set; }
    public int? MaxScore { get; set; }
    public int KeepCount { get; set; }
    public int DeleteCount { get; set; }
}

/// <summary>Filter of the review list. Label lists match exactly (any of them); "Unlabeled" adds threads without that label.</summary>
public sealed record ThreadQuery(
    string? Search = null, ThreadGroup? Group = null,
    IReadOnlyList<string>? Clients = null, bool ClientUnlabeled = false,
    IReadOnlyList<string>? Projects = null, bool ProjectUnlabeled = false,
    IReadOnlyList<string>? Topics = null, bool TopicUnlabeled = false,
    int Limit = Repository.ReviewListLimit);

/// <summary>One label value in use and how many threads carry it ("" = threads without the label).</summary>
public sealed class LabelCount
{
    public string Name { get; set; } = "";
    public int Threads { get; set; }
}

public sealed record ThreadLabels(IReadOnlyList<LabelCount> Clients, IReadOnlyList<LabelCount> Projects, IReadOnlyList<LabelCount> Topics);

public sealed record EmailWithAssessment(EmailRecord Email, EmailAssessment? Assessment);

public sealed partial class Repository
{
    static Repository()
    {
        DefaultTypeMap.MatchNamesWithUnderscores = true;
        SqlMapper.RemoveTypeMap(typeof(DateTime));
        SqlMapper.RemoveTypeMap(typeof(DateTime?));
        SqlMapper.AddTypeHandler(new DateTimeHandler());
    }

    public StateDatabase Db { get; }
    public Repository(StateDatabase db) => Db = db;

    // ------------------------------------------------------------------ settings
    public string? GetSetting(string key)
    {
        using var c = Db.Open();
        return c.ExecuteScalar<string?>("SELECT value FROM settings WHERE key=@key", new { key });
    }

    /// <summary>Several settings in one read; a key without a value is absent.</summary>
    public IReadOnlyDictionary<string, string> GetSettings(IReadOnlyCollection<string> keys)
    {
        using var c = Db.Open();
        return c.Query<(string Key, string? Value)>("SELECT key, value FROM settings WHERE key IN @keys", new { keys })
            .Where(x => x.Value is not null).ToDictionary(x => x.Key, x => x.Value!);
    }

    public void SetSetting(string key, string? value)
    {
        using var c = Db.Open();
        c.Execute("INSERT INTO settings(key,value) VALUES(@key,@value) ON CONFLICT(key) DO UPDATE SET value=excluded.value",
            new { key, value });
    }

    // ------------------------------------------------------------------ audit
    /// <summary>Who made a change: the running program (desktop app, CLI, MCP server) and the Windows account.</summary>
    private static Func<string> _actor = () => $"{System.Diagnostics.Process.GetCurrentProcess().ProcessName}/{Environment.UserName}";

    /// <summary>Who is writing (audit log, holds): a fixed value, or one that changes (the MCP client is known only once it connects).</summary>
    public static string Actor { get => _actor(); set => _actor = () => value; }

    public static void SetActor(Func<string> actor) => _actor = actor;

    public sealed class AuditEntry
    {
        public long Id { get; set; }
        public DateTime AtUtc { get; set; }
        public string Actor { get; set; } = "";
        public string Action { get; set; } = "";
        public string Entity { get; set; } = "";
        public string EntityId { get; set; } = "";
        public string Detail { get; set; } = "";
    }

    internal static void Audit(IDbConnection c, IDbTransaction? tx, string action, string entity = "", string entityId = "", string detail = "") =>
        c.Execute("INSERT INTO audit_log(at_utc,actor,action,entity,entity_id,detail) VALUES(@now,@Actor,@action,@entity,@entityId,@detail)",
            new { now = DateTime.UtcNow, Actor, action, entity, entityId, detail }, tx);

    /// <summary>Records one change made outside the repository's own write methods (settings, setup decisions).</summary>
    public void RecordAudit(string action, string entity = "", string entityId = "", string detail = "")
    {
        using var c = Db.Open();
        Audit(c, null, action, entity, entityId, detail);
    }

    public IReadOnlyList<AuditEntry> GetAuditLog(int limit = 1000)
    {
        using var c = Db.Open();
        return c.Query<AuditEntry>("SELECT * FROM audit_log ORDER BY id DESC LIMIT @limit", new { limit }).ToList();
    }

    private sealed class DateTimeHandler : SqlMapper.TypeHandler<DateTime>
    {
        public override void SetValue(IDbDataParameter parameter, DateTime value)
        {
            parameter.DbType = DbType.String;
            parameter.Value = (value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value)
                .ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);
        }

        public override DateTime Parse(object value) => value switch
        {
            DateTime d => DateTime.SpecifyKind(d, DateTimeKind.Utc),
            string s => DateTime.SpecifyKind(DateTime.Parse(s, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal), DateTimeKind.Utc),
            _ => throw new InvalidCastException($"Cannot convert {value.GetType()} to DateTime"),
        };
    }
}
