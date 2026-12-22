using System.Data;
using Dapper;
using Microsoft.Data.Sqlite;
using MailVault.Core.Domain;

namespace MailVault.Core.Data;

public sealed partial class Repository
{
    // ------------------------------------------------------------------ classification
    public IReadOnlyList<long> GetThreadIds()
    {
        using var c = Db.Open();
        return c.Query<long>("SELECT id FROM threads ORDER BY id").ToList();
    }

    /// <summary>
    /// The emails of a thread with only what classification reads (participants, subject, new text, folder, date) — not the
    /// full quoted body, which is most of the table: reclassifying a large archive reads a fraction of the data.
    /// </summary>
    public IReadOnlyList<EmailRecord> GetThreadEmailsForClassification(long threadId, IDbConnection c) =>
        c.Query<EmailRecord>("""
            SELECT id, sender_address, to_list, cc_list, bcc_list, subject, body_delta, folder_path, sent_utc
            FROM emails WHERE thread_id=@threadId AND purged=0 ORDER BY sent_utc, id
            """, new { threadId }).ToList();

    public IReadOnlyList<EmailRecord> GetThreadEmails(long threadId, IDbConnection? conn = null)
    {
        var c = conn ?? Db.Open();
        try
        {
            return c.Query<EmailRecord>("SELECT * FROM emails WHERE thread_id=@threadId AND purged=0 ORDER BY sent_utc, id",
                new { threadId }).ToList();
        }
        finally { if (conn is null) c.Dispose(); }
    }

    /// <summary>
    /// The emails of a thread with what a prompt shows. The full text (with every quoted message, most of the table) is read
    /// for the first email only, and only when its own text is short: the one case a prompt needs it
    /// (<see cref="Analysis.AnalysisPrompt.BodyFor"/>). BodyText is empty otherwise.
    /// </summary>
    public IReadOnlyList<EmailRecord> GetThreadEmailsForPrompt(long threadId, IDbConnection c)
    {
        var emails = c.Query<EmailRecord>("""
            SELECT id, thread_id, sent_utc, sender_name, sender_address, to_list, cc_list, subject, attachment_names, body_delta
            FROM emails WHERE thread_id=@threadId AND purged=0 ORDER BY sent_utc, id
            """, new { threadId }).ToList();
        if (emails.Count > 0 && (emails[0].BodyDelta ?? "").Length < Analysis.AnalysisPrompt.ShortBodyChars)
            emails[0].BodyText = c.ExecuteScalar<string?>("SELECT body_text FROM emails WHERE id=@Id", new { emails[0].Id }) ?? "";
        return emails;
    }

    /// <summary>
    /// The participants of a whole thread, but only the emails of one page (bodies cut to <paramref name="bodyChars"/> + 1
    /// characters, so the caller sees whether there is more), in thread order: reading page 1 of a thread of 900 emails
    /// must not read 900 bodies.
    /// </summary>
    public (IReadOnlyList<string> Participants, IReadOnlyList<EmailWithAssessment> Page) GetThreadPage(long threadId, int offset, int limit, int bodyChars)
    {
        using var perfScope = Diagnostics.Perf.Measure("Repository.GetThreadPage");
        using var c = Db.Open();
        var all = c.Query<EmailRecord>("""
            SELECT id, sender_address, to_list, cc_list, bcc_list FROM emails INDEXED BY ix_emails_people
            WHERE purged=0 AND thread_id=@threadId ORDER BY sent_utc, id
            """, new { threadId }).ToList();
        var participants = all.SelectMany(e => e.ParticipantAddresses()).Select(a => a.ToLowerInvariant())
            .Distinct().Order(StringComparer.Ordinal).ToList();
        var ids = all.Skip(offset).Take(limit).Select(e => e.Id).ToList();
        if (ids.Count == 0) return (participants, []);
        var emails = c.Query<EmailRecord>("""
            SELECT id, thread_id, sent_utc, sender_name, sender_address, to_list, cc_list, subject, attachment_names,
                   substr(body_delta, 1, @chars) AS body_delta
            FROM emails WHERE id IN @ids
            """, new { ids, chars = bodyChars + 1 }).ToDictionary(e => e.Id);
        var assess = c.Query<EmailAssessment>("SELECT * FROM assessments WHERE email_id IN @ids", new { ids }).ToDictionary(a => a.EmailId);
        return (participants, ids.Where(emails.ContainsKey).Select(id => new EmailWithAssessment(emails[id], assess.GetValueOrDefault(id))).ToList());
    }

    /// <summary>True when at least one email of the thread is decided KEEP (manual > rule > AI).</summary>
    public bool ThreadHasKeep(long threadId)
    {
        using var c = Db.Open();
        return c.ExecuteScalar<int>($"""
            SELECT EXISTS (SELECT 1 FROM assessments a WHERE a.thread_id = @threadId
                           AND {SqlText.FinalA} = 0)
            """, new { threadId }) == 1;
    }

    /// <summary>Live email ids of a thread in prompt order (sent, id), read from the people index only (v17).</summary>
    public IReadOnlyList<long> GetThreadEmailIds(long threadId, IDbConnection? conn = null)
    {
        var c = conn ?? Db.Open();
        try
        {
            return c.Query<long>("SELECT id FROM emails INDEXED BY ix_emails_people WHERE purged=0 AND thread_id=@threadId ORDER BY sent_utc, id",
                new { threadId }).ToList();
        }
        finally { if (conn is null) c.Dispose(); }
    }

    /// <summary>
    /// The scoring queue for a claim filter: threads a claim can hand out now, threads handed back and waiting
    /// (<c>release_threads</c>), and threads leased to someone else.
    /// </summary>
    public (int Claimable, int Deferred, int Leased) CountClaimQueue(Analysis.ClaimFilter filter)
    {
        using var c = Db.Open();
        var (where, p) = ClaimFilterSql(filter);
        p.Add("now", DateTime.UtcNow);
        using var r = c.ExecuteReader($"""
            SELECT COALESCE(SUM(CASE WHEN (analysis_status IN (0,5) OR (analysis_status=1 AND lease_until_utc < @now))
                                      AND (claim_deferred_until_utc IS NULL OR claim_deferred_until_utc <= @now) THEN 1 ELSE 0 END),0),
                   COALESCE(SUM(CASE WHEN (analysis_status IN (0,5) OR (analysis_status=1 AND lease_until_utc < @now))
                                      AND claim_deferred_until_utc > @now THEN 1 ELSE 0 END),0),
                   COALESCE(SUM(CASE WHEN analysis_status=1 AND lease_until_utc >= @now THEN 1 ELSE 0 END),0)
            FROM threads t WHERE "group" <> 0 {where}
            """, p);
        r.Read();
        return (r.GetInt32(0), r.GetInt32(1), r.GetInt32(2));
    }

    /// <summary>Extra WHERE terms (each starting with AND) for a claim filter on threads aliased <c>t</c>.</summary>
    private static (string Where, DynamicParameters P) ClaimFilterSql(Analysis.ClaimFilter f)
    {
        var p = new DynamicParameters();
        var sb = new System.Text.StringBuilder();
        if (f.Group is { } g) { sb.Append(" AND t.\"group\"=@g"); p.Add("g", (int)g); }
        if (!string.IsNullOrWhiteSpace(f.Client)) { sb.Append(" AND t.client_name LIKE @client ESCAPE '!'"); p.Add("client", SqlText.Contains(f.Client)); }
        if (!string.IsNullOrWhiteSpace(f.Project)) { sb.Append(" AND t.project_name LIKE @project ESCAPE '!'"); p.Add("project", SqlText.Contains(f.Project)); }
        if (f.ThreadIds is { Count: > 0 } ids) { sb.Append(" AND t.id IN @ids"); p.Add("ids", ids.ToArray()); }
        return (sb.ToString(), p);
    }

    public void UpdateClassifications(IEnumerable<(long ThreadId, Classification.ClassificationResult R)> results) =>
        UpdateClassificationsRetry(results.ToList());

    private void UpdateClassificationsRetry(IReadOnlyList<(long ThreadId, Classification.ClassificationResult R)> results) =>
        SqliteBusy.Retry(() => UpdateClassificationsCore(results));

    private void UpdateClassificationsCore(IEnumerable<(long ThreadId, Classification.ClassificationResult R)> results)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        c.Execute("""
            UPDATE threads SET "group"=@Group, client_name=@ClientName, project_name=@ProjectName, internal_topic=@InternalTopic,
              project_kind=@ProjectKind WHERE id=@ThreadId
            """,
            results.Select(x => new
            {
                x.ThreadId, Group = (int)x.R.Group, x.R.ClientName, x.R.ProjectName, x.R.InternalTopic,
                ProjectKind = x.R.ProjectKind is { } k ? KindText(k) : null,
            }), tx);
        tx.Commit();
    }

    // ------------------------------------------------------------------ manual classification
    /// <summary>A thread's manual classification: it wins over the rules on every reclassification until cleared.</summary>
    public sealed class ClassificationOverride
    {
        public long Id { get; set; }
        public ThreadGroup ClassOverrideGroup { get; set; }
        public string? ClassOverrideClient { get; set; }
        public string? ClassOverrideProject { get; set; }
        public string? ClassOverrideTopic { get; set; }
        public string? ClassOverrideNote { get; set; }
    }

    public Dictionary<long, ClassificationOverride> GetClassificationOverrides()
    {
        using var c = Db.Open();
        return c.Query<ClassificationOverride>("""
            SELECT id, class_override_group, class_override_client, class_override_project, class_override_topic, class_override_note
            FROM threads WHERE class_override_group IS NOT NULL
            """).ToDictionary(o => o.Id);
    }

    /// <summary>
    /// Classifies threads by hand and applies it at once. CLIENT needs a client (project optional → sub-folder); PROJECT needs a
    /// project (client optional — the kind is taken from the project rule of that name, one-off when a client is given);
    /// INTERNAL takes an optional topic.
    /// </summary>
    public int SetThreadClassification(IReadOnlyCollection<long> threadIds, ThreadGroup group, string? client, string? project,
        string? topic, string? note)
    {
        var n = SetThreadClassificationCore(threadIds, group, client, project, topic, note);
        Analysis.RetentionRules.Apply(this, [.. threadIds]);   // group/client/project rules follow the new group
        return n;
    }

    private int SetThreadClassificationCore(IReadOnlyCollection<long> threadIds, ThreadGroup group, string? client, string? project,
        string? topic, string? note)
    {
        client = string.IsNullOrWhiteSpace(client) ? null : client.Trim();
        project = string.IsNullOrWhiteSpace(project) ? null : project.Trim();
        topic = string.IsNullOrWhiteSpace(topic) ? null : topic.Trim();
        switch (group)
        {
            case ThreadGroup.Client when client is null: throw new ArgumentException("CLIENT needs a client name.");
            case ThreadGroup.Project when project is null: throw new ArgumentException("PROJECT needs a project name.");
            case ThreadGroup.Unclassified: throw new ArgumentException("Use clear to remove a manual classification.");
        }
        var rules = LoadRules();
        var result = ResolveOverride(rules, new ClassificationOverride
        {
            ClassOverrideGroup = group, ClassOverrideClient = client, ClassOverrideProject = project, ClassOverrideTopic = topic,
        });
        return SqliteBusy.Retry(() =>
        {
            using var c = Db.Open();
            using var tx = c.BeginTransaction();
            var n = c.Execute("""
                UPDATE threads SET class_override_group=@g, class_override_client=@client, class_override_project=@project,
                  class_override_topic=@topic, class_override_note=@note, class_override_utc=@now,
                  "group"=@g, client_name=@rc, project_name=@rp, internal_topic=@rt, project_kind=@kind
                WHERE id=@id
                """, threadIds.Select(id => new
                {
                    id, g = (int)group, client, project, topic, note, now = DateTime.UtcNow,
                    rc = result.ClientName, rp = result.ProjectName, rt = result.InternalTopic,
                    kind = result.ProjectKind is { } k ? KindText(k) : null,
                }), tx);
            Audit(c, tx, "classify.manual", "threads", string.Join(",", threadIds.Take(50)),
                $"{group.ToString().ToUpperInvariant()} client={client} project={project} topic={topic} note={note}");
            tx.Commit();
            return n;
        });
    }

    /// <summary>Removes manual classifications; the next reclassification applies the rules again.</summary>
    public int ClearThreadClassification(IReadOnlyCollection<long> threadIds) => SqliteBusy.Retry(() =>
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        var n = c.Execute("""
            UPDATE threads SET class_override_group=NULL, class_override_client=NULL, class_override_project=NULL,
              class_override_topic=NULL, class_override_note=NULL, class_override_utc=NULL
            WHERE id=@id AND class_override_group IS NOT NULL
            """, threadIds.Select(id => new { id }), tx);
        Audit(c, tx, "classify.manual_clear", "threads", string.Join(",", threadIds.Take(50)), $"{n} thread(s)");
        tx.Commit();
        return n;
    });

    /// <summary>The classification a manual override stands for (project kind taken from the matching project rule).</summary>
    public static Classification.ClassificationResult ResolveOverride(RuleSet rules, ClassificationOverride o)
    {
        switch (o.ClassOverrideGroup)
        {
            case ThreadGroup.Client:
                return new(ThreadGroup.Client, o.ClassOverrideClient, o.ClassOverrideProject, null,
                    o.ClassOverrideProject is null ? null : ProjectKind.Recurring);
            case ThreadGroup.Project:
            {
                var rule = rules.Projects.FirstOrDefault(p => string.Equals(p.ProjectName.Trim(), o.ClassOverrideProject, StringComparison.OrdinalIgnoreCase));
                var kind = rule?.EffectiveKind ?? (o.ClassOverrideClient is null ? ProjectKind.Internal : ProjectKind.OneOff);
                var client = o.ClassOverrideClient ?? (kind == ProjectKind.OneOff ? rule?.ClientName : null);
                return new(ThreadGroup.Project, client, o.ClassOverrideProject, null, kind);
            }
            default:
                return new(ThreadGroup.Internal, null, null, o.ClassOverrideTopic ?? Classification.ThreadClassifier.DefaultInternalTopic);
        }
    }
}
