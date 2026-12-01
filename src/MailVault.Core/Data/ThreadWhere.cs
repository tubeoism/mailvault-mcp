using Dapper;
using MailVault.Core.Domain;

namespace MailVault.Core.Data;

/// <summary>
/// The one builder of thread filters (threads aliased <c>t</c>) shared by the review list, the agent's search_threads and the
/// search page, so a filter means the same everywhere: names contain the text literally (% and _ escaped), a period covers
/// whole days, "unlabeled" matches a missing label, and the final decision is <see cref="SqlText.FinalA"/>.
/// </summary>
public sealed class ThreadWhere(DynamicParameters? parameters = null)
{
    private readonly List<string> _where = [];
    public DynamicParameters Parameters { get; } = parameters ?? new DynamicParameters();

    /// <summary>The conditions joined with AND ("1 = 1" when there are none).</summary>
    public string Sql => _where.Count == 0 ? "1 = 1" : string.Join(" AND ", _where);

    public ThreadWhere Add(string condition) { _where.Add(condition); return this; }

    public ThreadWhere Group(ThreadGroup? group)
    {
        if (group is { } g) { _where.Add("t.\"group\" = @tw_group"); Parameters.Add("tw_group", (int)g); }
        return this;
    }

    public ThreadWhere Status(int? status)
    {
        if (status is { } s) { _where.Add("t.analysis_status = @tw_status"); Parameters.Add("tw_status", s); }
        return this;
    }

    /// <summary>Words in the subject, client, project, internal topic or AI summary.</summary>
    public ThreadWhere Text(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return this;
        _where.Add("""
            (t.subject LIKE @tw_text ESCAPE '!' OR t.client_name LIKE @tw_text ESCAPE '!' OR t.project_name LIKE @tw_text ESCAPE '!'
             OR t.internal_topic LIKE @tw_text ESCAPE '!' OR t.problem_context LIKE @tw_text ESCAPE '!')
            """);
        Parameters.Add("tw_text", SqlText.Contains(text));
        return this;
    }

    public ThreadWhere ClientContains(string? client) => Contains("client_name", "tw_client", client);
    public ThreadWhere ProjectContains(string? project) => Contains("project_name", "tw_project", project);

    private ThreadWhere Contains(string column, string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return this;
        _where.Add($"t.{column} LIKE @{name} ESCAPE '!'");
        Parameters.Add(name, SqlText.Contains(value));
        return this;
    }

    public ThreadWhere Clients(IReadOnlyList<string>? names, bool unlabeled) => Label("client_name", "tw_clients", names, unlabeled);
    public ThreadWhere Projects(IReadOnlyList<string>? names, bool unlabeled) => Label("project_name", "tw_projects", names, unlabeled);
    public ThreadWhere Topics(IReadOnlyList<string>? names, bool unlabeled) => Label("internal_topic", "tw_topics", names, unlabeled);

    /// <summary>Any of the given exact labels, or (when <paramref name="unlabeled"/>) no label at all.</summary>
    private ThreadWhere Label(string column, string name, IReadOnlyList<string>? values, bool unlabeled)
    {
        var parts = new List<string>();
        if (values is { Count: > 0 }) { parts.Add($"t.{column} IN @{name}"); Parameters.Add(name, values); }
        if (unlabeled) parts.Add($"(t.{column} IS NULL OR t.{column} = '')");
        if (parts.Count > 0) _where.Add("(" + string.Join(" OR ", parts) + ")");
        return this;
    }

    /// <summary>Threads active in the period: last email on/after <paramref name="from"/>, first email on/before <paramref name="lastDay"/>.</summary>
    public ThreadWhere Period(DateTime? from, DateTime? lastDay)
    {
        if (from is { } f) { _where.Add("t.last_sent_utc >= @tw_from"); Parameters.Add("tw_from", f); }
        if (lastDay is { } l) { _where.Add("t.first_sent_utc < @tw_to"); Parameters.Add("tw_to", l.AddDays(1)); }
        return this;
    }

    public ThreadWhere Manual(bool? manual)
    {
        if (manual is { } m) _where.Add(m ? "t.class_override_group IS NOT NULL" : "t.class_override_group IS NULL");
        return this;
    }

    /// <summary>A participant (sender, To or Cc) whose address or domain contains <paramref name="domain"/>; reads the people index only.</summary>
    public ThreadWhere Domain(string? domain)
    {
        if (string.IsNullOrWhiteSpace(domain)) return this;
        _where.Add("""
            EXISTS (SELECT 1 FROM emails tw_e INDEXED BY ix_emails_people WHERE tw_e.purged = 0 AND tw_e.thread_id = t.id
                    AND (tw_e.sender_address LIKE @tw_dom ESCAPE '!' OR tw_e.to_list LIKE @tw_dom ESCAPE '!' OR tw_e.cc_list LIKE @tw_dom ESCAPE '!'))
            """);
        Parameters.Add("tw_dom", SqlText.Contains(domain.Trim().TrimStart('@')));
        return this;
    }

    /// <summary>KEEP = has a KEEP email, DELETE = has a DELETE email, ALL_DELETE = decided emails are all DELETE.</summary>
    public ThreadWhere Disposition(string? disposition)
    {
        string Has(int d) => $"EXISTS (SELECT 1 FROM assessments a WHERE a.thread_id = t.id AND {SqlText.FinalA} = {d})";
        switch (disposition?.Trim().ToUpperInvariant())
        {
            case null or "": break;
            case "KEEP": _where.Add(Has(0)); break;
            case "DELETE": _where.Add(Has(1)); break;
            case "ALL_DELETE": _where.Add($"{Has(1)} AND NOT {Has(0)}"); break;
            default: throw new ArgumentException("disposition must be KEEP, DELETE or ALL_DELETE.");
        }
        return this;
    }

    /// <summary>Leaves out the cold tier: threads whose decided emails are all DELETE.</summary>
    public ThreadWhere NotColdOnly()
    {
        _where.Add($"""
            NOT (EXISTS (SELECT 1 FROM assessments x WHERE x.thread_id = t.id)
                 AND NOT EXISTS (SELECT 1 FROM assessments x WHERE x.thread_id = t.id AND {SqlText.FinalX} = 0))
            """);
        return this;
    }
}
