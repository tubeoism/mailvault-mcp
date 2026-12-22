using System.Globalization;
using Dapper;
using MailVault.Core.Analysis;
using MailVault.Core.Classification;
using MailVault.Core.Data;
using MailVault.Core.Domain;
using MailVault.Core.Setup;

namespace MailVault.Core.Agent;

/// <summary>
/// The agent-facing (MCP) versions of writes that change many emails at once. Like update_settings and purge_deleted they
/// are two-phase: the first call only previews the effect and returns a token bound to that exact request; the write runs
/// when the same request comes back with the token, after the user approved the preview. The desktop app and the CLI,
/// where the user acts directly, call the one-phase methods.
/// </summary>
public sealed partial class WorkspaceOperations
{
    private static readonly int TokenMinutes = (int)ConfirmTokens.DefaultLifetime.TotalMinutes;

    /// <summary>Two-phase <see cref="TagParticipants"/>: the preview lists each key's current tag and the new one.</summary>
    public ToolResult TagParticipants(IReadOnlyList<TagItem> items, string? confirmToken)
    {
        if (items.Count == 0) throw new ArgumentException("No items.");
        var payload = items.Select(i => new { i.Key, i.Tag, i.ClientName, i.Project, i.Role }).ToList();
        if (!string.IsNullOrWhiteSpace(confirmToken))
        {
            Confirmations.Redeem(confirmToken, "tag_participants", payload);
            return new ToolResult(TagParticipants(items), NextSteps: ["Run start_reclassify (dryRun first) to apply the new tags to the threads."]);
        }
        var rules = repo.LoadRules();
        var changes = items.Select(i =>
        {
            if (string.IsNullOrWhiteSpace(i.Key)) throw new ArgumentException("Every item needs a key (domain or address).");
            var tag = ParseTag(i.Tag);
            if (tag == ParticipantTag.Client && string.IsNullOrWhiteSpace(i.ClientName))
                throw new ArgumentException($"{i.Key}: CLIENT needs clientName.");
            var (now, name) = DomainDiscovery.CurrentTag(i.Key, rules);
            return new
            {
                i.Key,
                From = now == ParticipantTag.None ? "NONE" : now.ToString().ToUpperInvariant() + (name is null ? "" : $" ({name})"),
                To = tag.ToString().ToUpperInvariant() + (string.IsNullOrWhiteSpace(i.ClientName) ? "" : $" ({i.ClientName})"),
            };
        }).ToList();
        var token = Confirmations.Issue("tag_participants", payload);
        return new ToolResult(new WritePreview("tag_participants", changes, token, TokenMinutes), null,
            ["Show this table to the user; only after explicit approval call tag_participants again with the same items and confirmToken."]);
    }

    /// <summary>Two-phase <see cref="SetRetentionRule"/>: the preview says how many assessed emails the rule matches and changes.</summary>
    public ToolResult SetRetentionRule(string action, string kind, string? value, string? note, string? confirmToken)
    {
        var a = ParseRuleAction(action);
        var (k, v) = RetentionRules.Normalize(kind, value);
        var payload = new { action = a, k, v, note };
        if (!string.IsNullOrWhiteSpace(confirmToken))
        {
            Confirmations.Redeem(confirmToken, "set_retention_rule", payload);
            return new ToolResult(SetRetentionRule(action, kind, value, note));
        }
        var (matching, changing) = RetentionRules.Preview(repo, a, k, v);
        var token = Confirmations.Issue("set_retention_rule", payload);
        return new ToolResult(new WritePreview("set_retention_rule",
                new { Rule = $"always {(a == Disposition.Keep ? "KEEP" : "DELETE")} {k}={v}", MatchingAssessedEmails = matching, DecisionsChanged = changing },
                token, TokenMinutes),
            a == Disposition.Delete ? ["Emails not scored yet that it matches are decided DELETE without the AI."] : null,
            ["Show the counts to the user; only after explicit approval call set_retention_rule again with the same arguments and confirmToken."]);
    }

    /// <summary>Two-phase <see cref="SetThreshold(int)"/>: the preview says how many AI decisions flip each way.</summary>
    public ToolResult SetThreshold(int threshold, string? confirmToken)
    {
        if (threshold is < 1 or > 5) throw new ArgumentException("threshold must be 1–5.");
        var payload = new { threshold };
        if (!string.IsNullOrWhiteSpace(confirmToken))
        {
            Confirmations.Redeem(confirmToken, "set_threshold", payload);
            return new ToolResult(SetThreshold(threshold));
        }
        using var c = repo.Db.Open();
        // only emails the AI score decides: no manual choice, no rule
        var (toKeep, toDelete) = c.QuerySingle<(int, int)>("""
            SELECT COALESCE(SUM(CASE WHEN ai_disposition=1 AND retention_score >= @threshold THEN 1 ELSE 0 END),0),
                   COALESCE(SUM(CASE WHEN ai_disposition=0 AND retention_score <  @threshold THEN 1 ELSE 0 END),0)
            FROM assessments WHERE source <> 'rule' AND override_disposition IS NULL AND rule_disposition IS NULL
            """, new { threshold });
        var token = Confirmations.Issue("set_threshold", payload);
        return new ToolResult(new WritePreview("set_threshold",
                new { From = WorkspaceSettings.Get(repo, WorkspaceSettings.Threshold), To = threshold.ToString(CultureInfo.InvariantCulture), DeleteToKeep = toKeep, KeepToDelete = toDelete },
                token, TokenMinutes), null,
            ["Show the counts to the user; only after explicit approval call set_threshold again with the same threshold and confirmToken."]);
    }

    /// <summary>Largest number of emails set_disposition changes without a preview.</summary>
    public const int MaxUnconfirmedDispositions = 20;

    /// <summary>
    /// <see cref="SetDisposition(IReadOnlyCollection{long}?, IReadOnlyCollection{long}?, string, string?)"/> for agents: a few
    /// emails at once, more (counted after the threads are expanded) only after a preview. The confirmed call changes exactly
    /// the previewed emails, not those that joined the threads since.
    /// </summary>
    public object SetDisposition(IReadOnlyCollection<long>? emailIds, IReadOnlyCollection<long>? threadIds, string disposition, string? reason, string? confirmToken)
    {
        var d = ParseDisposition(disposition);
        var payload = new { e = (emailIds ?? []).Order().ToList(), t = (threadIds ?? []).Order().ToList(), d, reason };
        if (!string.IsNullOrWhiteSpace(confirmToken))
            return SetDisposition((IReadOnlyCollection<long>)Confirmations.Redeem(confirmToken, "set_disposition", payload)!, d, reason);
        var ids = DispositionTargets(emailIds, threadIds);
        if (ids.Count <= MaxUnconfirmedDispositions) return SetDisposition(ids, d, reason);
        int keep = 0, delete = 0, manual = 0;
        using (var c = repo.Db.Open())
            foreach (var part in ids.Chunk(500))
            {
                var n = c.QuerySingle<(int Keep, int Delete, int Manual)>($"""
                    SELECT COALESCE(SUM({SqlText.Final}=0),0), COALESCE(SUM({SqlText.Final}=1),0), COUNT(override_disposition)
                    FROM assessments WHERE email_id IN @part
                    """, new { part });
                (keep, delete, manual) = (keep + n.Keep, delete + n.Delete, manual + n.Manual);
            }
        var token = Confirmations.Issue("set_disposition", payload, state: ids.ToArray());
        return new ToolResult(new WritePreview("set_disposition",
                new { To = d?.ToString().ToUpperInvariant() ?? "AI", Emails = ids.Count, NowKeep = keep, NowDelete = delete, NowDecidedByHand = manual, Reason = reason },
                token, TokenMinutes), null,
            ["Show the counts to the user; only after explicit approval call set_disposition again with the same arguments and confirmToken. Do not split the request into smaller ones."]);
    }

    private static Disposition ParseRuleAction(string? action) => (action ?? "").Trim().ToUpperInvariant() switch
    {
        "KEEP" => Disposition.Keep,
        "DELETE" => Disposition.Delete,
        _ => throw new ArgumentException("action must be KEEP or DELETE."),
    };
}
