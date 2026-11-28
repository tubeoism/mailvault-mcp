using System.Text.RegularExpressions;
using Dapper;
using MailVault.Core.Data;
using MailVault.Core.Domain;

namespace MailVault.Core.Classification;

/// <summary>ProjectParty = an external party of one project only (target, advisor…); it does not change the global tags.</summary>
public enum ParticipantTag { None, Internal, Client, Neutral, ProjectParty }

/// <summary>A domain (or, for public mail providers, an individual address) found in the extracted emails.</summary>
public sealed class DiscoveredParticipant
{
    public required string Key { get; init; }            // "delta.vn" or "lan.omega@gmail.com"
    public bool IsAddress { get; init; }
    public int Emails { get; init; }
    public int Threads { get; init; }
    public string DisplayNames { get; init; } = "";
    public string SampleSubjects { get; init; } = "";
    public string? SuggestedName { get; init; }
    public ParticipantTag CurrentTag { get; init; }
    public string? CurrentClientName { get; init; }
    public DateTime? FirstSeenUtc { get; init; }
    public DateTime? LastSeenUtc { get; init; }
}

/// <summary>
/// Lists every external domain seen in the workspace (senders and recipients), with volume, sample subjects and a
/// suggested client code taken from recurring subject prefixes (e.g. "DELTA: Review of Jul" → "DELTA").
/// Public mail providers (gmail.com, yahoo…) are broken down per address because clients often use them.
/// </summary>
public static partial class DomainDiscovery
{
    public static readonly HashSet<string> PublicDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "gmail.com", "googlemail.com", "yahoo.com", "yahoo.com.vn", "yahoo.co.jp", "ymail.com", "hotmail.com", "hotmail.com.vn",
        "outlook.com", "outlook.com.vn", "live.com", "msn.com", "icloud.com", "me.com", "aol.com", "qq.com", "163.com", "126.com",
        "naver.com", "zoho.com", "proton.me", "protonmail.com", "gmx.com", "mail.ru", "fpt.vn", "vnn.vn",
    };

    [GeneratedRegex(@"([^;<>]*?)\s*<([^<>\s;]+@[^<>\s;]+)>|([A-Za-z0-9._%+'\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,})")]
    private static partial Regex NamedAddress();

    // Leading client code: "[SIGMA] …", "DELTA: …", "Theta - …", "Kappa/ Oct 2016", "OMEGA_…"
    [GeneratedRegex(@"^\s*(?:\[([^\]]{2,30})\]|([\p{L}0-9&][\p{L}0-9&\.\- ]{1,24}?)\s*[-:/_：|])")]
    private static partial Regex LeadingCode();

    private sealed class Acc
    {
        public int Emails;
        public readonly HashSet<long> Threads = [];
        public readonly Dictionary<string, int> Names = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, int> Subjects = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, int> Codes = new(StringComparer.OrdinalIgnoreCase);
        public DateTime? First, Last;
    }

    private sealed class Row
    {
        public long? ThreadId { get; set; }
        public string? SenderName { get; set; }
        public string? SenderAddress { get; set; }
        public string ToList { get; set; } = "";
        public string CcList { get; set; } = "";
        public string BccList { get; set; } = "";
        public string Subject { get; set; } = "";
        public string NormalizedSubject { get; set; } = "";
        public DateTime? SentUtc { get; set; }
    }

    // Aggregates per participant without the tags (tags depend on the rules, which change more often than the emails).
    private sealed record Aggregate(string Key, int Emails, int Threads, string DisplayNames, string SampleSubjects, string? SuggestedName,
        DateTime? First, DateTime? Last);

    // One snapshot per database, reused while the live emails are unchanged (same count, highest id and thread assignment).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Stamp, IReadOnlyList<Aggregate> Items)> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<DiscoveredParticipant> Discover(Repository repo, RuleSet rules, int minEmails = 1)
    {
        using var perfScope = Diagnostics.Perf.Measure("DomainDiscovery.Discover");
        return Aggregates(repo)
            .Where(a => a.Emails >= minEmails)
            .Select(a =>
            {
                var (tag, client) = CurrentTag(a.Key, rules);
                return new DiscoveredParticipant
                {
                    Key = a.Key,
                    IsAddress = a.Key.Contains('@'),
                    Emails = a.Emails,
                    Threads = a.Threads,
                    DisplayNames = a.DisplayNames,
                    SampleSubjects = a.SampleSubjects,
                    SuggestedName = a.SuggestedName,
                    CurrentTag = tag,
                    CurrentClientName = client,
                    FirstSeenUtc = a.First,
                    LastSeenUtc = a.Last,
                };
            })
            .OrderBy(d => d.CurrentTag == ParticipantTag.Internal)
            .ThenByDescending(d => d.Emails)
            .ToList();
    }

    private static IReadOnlyList<Aggregate> Aggregates(Repository repo)
    {
        string stamp;
        using (var c = repo.Db.Open())
            stamp = c.QuerySingle<(long N, long Max, long Threads)>(
                "SELECT COUNT(*), COALESCE(MAX(id),0), COALESCE(SUM(thread_id),0) FROM emails INDEXED BY ix_emails_stats WHERE purged=0").ToString();
        if (Cache.TryGetValue(repo.Db.Path, out var hit) && hit.Stamp == stamp) return hit.Items;
        var items = Compute(repo);
        Cache[repo.Db.Path] = (stamp, items);
        return items;
    }

    private static IReadOnlyList<Aggregate> Compute(Repository repo)
    {
        var acc = new Dictionary<string, Acc>(StringComparer.OrdinalIgnoreCase);
        using (var c = repo.Db.Open())
        {
            // ix_emails_people covers every column read here: the bodies are never touched (v17).
            foreach (var r in c.Query<Row>("""
                SELECT thread_id, sender_name, sender_address, to_list, cc_list, bcc_list, subject, normalized_subject, sent_utc
                FROM emails INDEXED BY ix_emails_people WHERE purged=0
                """, buffered: false))
            {
                var participants = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                if (AddressParser.IsSmtp(r.SenderAddress)) participants[r.SenderAddress!.Trim()] = r.SenderName;
                foreach (var list in new[] { r.ToList, r.CcList, r.BccList })
                    foreach (Match m in NamedAddress().Matches(list ?? ""))
                    {
                        var addr = (m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value).Trim();
                        var name = m.Groups[1].Success ? m.Groups[1].Value.Trim().Trim('"', '\'') : null;
                        participants.TryAdd(addr, name);
                    }

                var code = ExtractCode(r.NormalizedSubject);
                var keysThisEmail = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (addr, name) in participants)
                {
                    var domain = AddressParser.Domain(addr);
                    if (domain is null) continue;
                    var key = PublicDomains.Contains(domain) ? addr.ToLowerInvariant() : domain;
                    if (!keysThisEmail.Add(key)) continue;
                    if (!acc.TryGetValue(key, out var a)) acc[key] = a = new Acc();
                    a.Emails++;
                    if (r.ThreadId is { } t) a.Threads.Add(t);
                    if (!string.IsNullOrWhiteSpace(name) && !name.Contains('@')) Bump(a.Names, name);
                    if (r.Subject.Length > 0) Bump(a.Subjects, Text.TextNormalizer.Truncate(r.Subject, 70));
                    if (code is not null) Bump(a.Codes, code);
                    if (r.SentUtc is { } d)
                    {
                        a.First = a.First is null || d < a.First ? d : a.First;
                        a.Last = a.Last is null || d > a.Last ? d : a.Last;
                    }
                }
            }
        }

        return acc.Select(kv => new Aggregate(kv.Key, kv.Value.Emails, kv.Value.Threads.Count,
                string.Join("; ", Top(kv.Value.Names, 3)), string.Join(" | ", Top(kv.Value.Subjects, 3)), Suggest(kv.Value),
                kv.Value.First, kv.Value.Last))
            .ToList();
    }

    /// <summary>Most frequent subject code if it covers at least a quarter of the participant's emails.</summary>
    private static string? Suggest(Acc a)
    {
        if (a.Codes.Count == 0) return null;
        var (code, n) = a.Codes.OrderByDescending(kv => kv.Value).Select(kv => (kv.Key, kv.Value)).First();
        return n * 4 >= a.Emails && n >= 2 ? code : null;
    }

    internal static string? ExtractCode(string? normalizedSubject)
    {
        if (string.IsNullOrWhiteSpace(normalizedSubject)) return null;
        var m = LeadingCode().Match(normalizedSubject);
        if (!m.Success) return null;
        var raw = (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Trim();
        // Drop trailing year / period tokens: "sigma vietnam 2015" → "sigma vietnam"
        raw = Regex.Replace(raw, @"[\s\-_/]*(19|20)\d{2}.*$", "").Trim();
        if (raw.Length < 2 || raw.Any(char.IsDigit) && raw.Length < 4) return null;
        if (raw.Split(' ').Length > 3) return null;
        return raw.ToUpperInvariant();
    }

    public static (ParticipantTag Tag, string? ClientName) CurrentTag(string key, RuleSet rules)
    {
        // Evaluate the tag as if 'key' were a participant: domains are tested with a synthetic address.
        var probe = key.Contains('@') ? key : "x@" + key;
        var client = rules.ClientDomains
            .Where(c => !string.IsNullOrWhiteSpace(c.Domain) && AddressParser.ParticipantMatches(probe, c.Domain))
            .OrderByDescending(c => AddressParser.IsAddressPattern(c.Domain)).ThenByDescending(c => c.Domain.Length)
            .FirstOrDefault();
        if (client is not null) return (ParticipantTag.Client, client.ClientName);
        if (rules.InternalDomains.Any(i => AddressParser.ParticipantMatches(probe, i.Domain))) return (ParticipantTag.Internal, null);
        if (rules.Neutral.Any(n => AddressParser.ParticipantMatches(probe, n.Pattern))) return (ParticipantTag.Neutral, null);
        var party = rules.Projects
            .SelectMany(p => p.Parties.Select(x => (p, x)))
            .FirstOrDefault(px => AddressParser.ParticipantMatches(probe, px.x.Pattern));
        if (party.p is not null) return (ParticipantTag.ProjectParty, $"{party.p.ProjectName} ({party.x.Role})");
        return (ParticipantTag.None, null);
    }

    /// <summary>
    /// Applies a tag to a participant key by rewriting the rule lists (removes conflicting global rules for the same key).
    /// <see cref="ParticipantTag.ProjectParty"/> adds the key to <paramref name="project"/>'s parties with <paramref name="role"/>
    /// (the key may stay a party of other projects); <see cref="ParticipantTag.None"/> also removes it from every project.
    /// </summary>
    public static void ApplyTag(RuleSet rules, string key, ParticipantTag tag, string? clientName, string? project = null, string? role = null)
    {
        var k = key.Trim().ToLowerInvariant();
        if (tag == ParticipantTag.ProjectParty)
        {
            var p = rules.Projects.FirstOrDefault(x => string.Equals(x.ProjectName.Trim(), project?.Trim(), StringComparison.OrdinalIgnoreCase))
                    ?? throw new ArgumentException($"Project '{project}' not found.");
            p.Parties.RemoveAll(x => string.Equals(x.Pattern.Trim(), k, StringComparison.OrdinalIgnoreCase));
            p.Parties.Add(new ProjectParty { Pattern = k, Role = PartyRoles.Normalize(role), Name = string.IsNullOrWhiteSpace(clientName) ? null : clientName.Trim() });
            return;
        }
        if (tag == ParticipantTag.None)
            foreach (var p in rules.Projects) p.Parties.RemoveAll(x => string.Equals(x.Pattern.Trim(), k, StringComparison.OrdinalIgnoreCase));
        rules.ClientDomains.RemoveAll(r => string.Equals(r.Domain.Trim(), k, StringComparison.OrdinalIgnoreCase));
        rules.InternalDomains.RemoveAll(r => string.Equals(r.Domain.Trim(), k, StringComparison.OrdinalIgnoreCase));
        rules.Neutral.RemoveAll(r => string.Equals(r.Pattern.Trim(), k, StringComparison.OrdinalIgnoreCase));
        switch (tag)
        {
            case ParticipantTag.Client when !string.IsNullOrWhiteSpace(clientName):
                rules.ClientDomains.Add(new ClientDomainRule { Domain = k, ClientName = clientName.Trim() });
                break;
            case ParticipantTag.Internal:
                rules.InternalDomains.Add(new InternalDomainRule { Domain = k });
                break;
            case ParticipantTag.Neutral:
                rules.Neutral.Add(new NeutralParticipantRule { Pattern = k });
                break;
        }
    }

    private static void Bump(Dictionary<string, int> d, string k) => d[k] = d.TryGetValue(k, out var n) ? n + 1 : 1;

    private static IEnumerable<string> Top(Dictionary<string, int> d, int n) =>
        d.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).Take(n).Select(kv => kv.Key);
}
