using System.Globalization;
using System.Text;
using Dapper;
using MailVault.Core.Data;
using MailVault.Core.Domain;

namespace MailVault.Core.Analysis;

/// <summary>A rule set by the archive owner: always keep, or always delete, the emails it matches.</summary>
/// <param name="Kind">
/// group (CLIENT / PROJECT / INTERNAL), client (client name), project (project name), sender (address or domain),
/// subject (words in the subject, accents ignored) or attachment (has an attachment; value = extensions such as
/// "pdf, docx", empty = any).
/// </param>
public sealed record RetentionRule(long Id, Disposition Action, string Kind, string Value, string? Note, DateTime CreatedUtc);

/// <summary>
/// Deterministic keep/delete rules applied on top of the AI score. Order of decision for each email:
/// manual override → retention rule → AI score against the threshold. When rules disagree, "always keep" wins.
/// The rule decision is stored per assessment (<c>rule_disposition</c>, <c>rule_id</c>) and recomputed whenever rules,
/// analyses or groups change.
/// </summary>
public static class RetentionRules
{
    public static readonly IReadOnlyList<string> Kinds = ["group", "client", "project", "sender", "subject", "attachment"];

    private sealed class RuleRow
    {
        public long Id { get; set; }
        public int Action { get; set; }
        public string Kind { get; set; } = "";
        public string Value { get; set; } = "";
        public string? Note { get; set; }
        public string CreatedUtc { get; set; } = "";
    }

    private sealed class Target
    {
        public long EmailId { get; set; }
        public string? SenderAddress { get; set; }
        public string? Subject { get; set; }
        public string? AttachmentNames { get; set; }
        public int AttachmentCount { get; set; }
        public int Group { get; set; }
        public string? ClientName { get; set; }
        public string? ProjectName { get; set; }
        public int? RuleDisposition { get; set; }
        public long? RuleId { get; set; }
    }

    public static IReadOnlyList<RetentionRule> List(Repository repo)
    {
        using var c = repo.Db.Open();
        return c.Query<RuleRow>("SELECT id, action, kind, value, note, created_utc AS CreatedUtc FROM retention_rules ORDER BY action, kind, value")
            .Select(r => new RetentionRule(r.Id, (Disposition)r.Action, r.Kind, r.Value, r.Note,
                DateTime.Parse(r.CreatedUtc, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal)))
            .ToList();
    }

    /// <summary>Validates and stores a rule, re-applies all rules and audits; returns the new rule.</summary>
    public static RetentionRule Add(Repository repo, Disposition action, string kind, string? value, string? note)
    {
        var k = (kind ?? "").Trim().ToLowerInvariant();
        if (!Kinds.Contains(k)) throw new ArgumentException($"kind must be one of: {string.Join(", ", Kinds)}.");
        var v = (value ?? "").Trim();
        if (k == "group")
        {
            v = v.ToUpperInvariant();
            if (v is not ("CLIENT" or "PROJECT" or "INTERNAL")) throw new ArgumentException("value of a group rule must be CLIENT, PROJECT or INTERNAL.");
        }
        else if (k != "attachment" && v.Length == 0) throw new ArgumentException($"A {k} rule needs a value.");
        if (v.Length > 200) throw new ArgumentException("value is longer than 200 characters.");
        long id;
        using (var c = repo.Db.Open())
        {
            id = c.ExecuteScalar<long>("""
                INSERT INTO retention_rules(action, kind, value, note, created_utc) VALUES(@action, @k, @v, @note, @now);
                SELECT last_insert_rowid();
                """, new { action = (int)action, k, v, note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(), now = DateTime.UtcNow.ToString("O") });
        }
        repo.RecordAudit("retention_rule.add", "retention_rule", id.ToString(CultureInfo.InvariantCulture),
            $"{(action == Disposition.Keep ? "always keep" : "always delete")} {k}={v}");
        Apply(repo);
        return List(repo).First(r => r.Id == id);
    }

    /// <summary>Removes a rule and re-applies the others; false when it does not exist.</summary>
    public static bool Remove(Repository repo, long id)
    {
        int n;
        using (var c = repo.Db.Open())
            n = c.Execute("DELETE FROM retention_rules WHERE id=@id", new { id });
        if (n == 0) return false;
        repo.RecordAudit("retention_rule.remove", "retention_rule", id.ToString(CultureInfo.InvariantCulture));
        Apply(repo);
        return true;
    }

    /// <summary>
    /// Recomputes the rule decision of every assessed email (or only those of <paramref name="threadIds"/>); only rows whose
    /// decision changes are written. Returns how many changed.
    /// </summary>
    public static int Apply(Repository repo, params long[] threadIds)
    {
        using var perfScope = Diagnostics.Perf.Measure("RetentionRules.Apply");
        var rules = List(repo);
        using var c = repo.Db.Open();
        var where = threadIds.Length > 0 ? "WHERE a.thread_id IN @threadIds" : "";
        var targets = c.Query<Target>($"""
            SELECT a.email_id AS EmailId, e.sender_address AS SenderAddress, e.subject AS Subject, e.attachment_names AS AttachmentNames,
                   e.attachment_count AS AttachmentCount, t."group" AS "Group", t.client_name AS ClientName, t.project_name AS ProjectName,
                   a.rule_disposition AS RuleDisposition, a.rule_id AS RuleId
            FROM assessments a JOIN emails e ON e.id = a.email_id JOIN threads t ON t.id = a.thread_id
            {where}
            """, new { threadIds }).ToList();
        var changes = new List<object>();
        foreach (var t in targets)
        {
            var match = Decide(rules, t);
            int? disp = match is null ? null : (int)match.Action;
            long? rid = match?.Id;
            if (disp != t.RuleDisposition || rid != t.RuleId) changes.Add(new { id = t.EmailId, disp, rid });
        }
        if (changes.Count == 0) return 0;
        using var tx = c.BeginTransaction();
        c.Execute("UPDATE assessments SET rule_disposition=@disp, rule_id=@rid WHERE email_id=@id", changes, tx);
        tx.Commit();
        return changes.Count;
    }

    /// <summary>The rule deciding this email: any matching "always keep" rule first, else a matching "always delete" one.</summary>
    private static RetentionRule? Decide(IReadOnlyList<RetentionRule> rules, Target t) =>
        rules.Where(r => r.Action == Disposition.Keep).FirstOrDefault(r => Matches(r, t))
        ?? rules.Where(r => r.Action == Disposition.Delete).FirstOrDefault(r => Matches(r, t));

    private static bool Matches(RetentionRule r, Target t) => r.Kind switch
    {
        "group" => ((ThreadGroup)t.Group).ToString().Equals(r.Value, StringComparison.OrdinalIgnoreCase),
        "client" => string.Equals(t.ClientName?.Trim(), r.Value, StringComparison.OrdinalIgnoreCase),
        "project" => string.Equals(t.ProjectName?.Trim(), r.Value, StringComparison.OrdinalIgnoreCase),
        "sender" => SenderMatches(t.SenderAddress, r.Value),
        "subject" => Fold(t.Subject).Contains(Fold(r.Value), StringComparison.Ordinal),
        "attachment" => AttachmentMatches(t, r.Value),
        _ => false,
    };

    /// <summary>A full address matches itself; a domain matches its addresses and its sub-domains (abc.vn ⊃ mail.abc.vn).</summary>
    private static bool SenderMatches(string? address, string value)
    {
        if (string.IsNullOrWhiteSpace(address)) return false;
        var a = address.Trim().ToLowerInvariant();
        var v = value.Trim().ToLowerInvariant().TrimStart('@');
        if (v.Contains('@')) return a == v;
        var domain = a[(a.LastIndexOf('@') + 1)..];
        return domain == v || domain.EndsWith("." + v, StringComparison.Ordinal);
    }

    private static bool AttachmentMatches(Target t, string value)
    {
        if (t.AttachmentCount <= 0) return false;
        var wanted = value.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Select(x => "." + x.Trim().TrimStart('.').ToLowerInvariant()).ToList();
        if (wanted.Count == 0) return true;
        var names = (t.AttachmentNames ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return names.Any(n => wanted.Any(w => n.EndsWith(w, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Lower case without Vietnamese accents (đ → d), so "hoa don" finds "Hóa đơn".</summary>
    internal static string Fold(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var d = s.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (var ch in d)
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) sb.Append(ch);
        return sb.ToString().Replace('đ', 'd').Replace('Đ', 'D').ToLowerInvariant();
    }
}
