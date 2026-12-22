using System.Data;
using Dapper;
using Microsoft.Data.Sqlite;
using MailVault.Core.Domain;

namespace MailVault.Core.Data;

public sealed partial class Repository
{
    // ------------------------------------------------------------------ rules
    public RuleSet LoadRules()
    {
        using var c = Db.Open();
        return new RuleSet
        {
            InternalDomains = c.Query<InternalDomainRule>("SELECT * FROM internal_domains ORDER BY id").ToList(),
            ClientDomains = c.Query<ClientDomainRule>("SELECT * FROM client_domains ORDER BY id").ToList(),
            Projects = LoadProjects(c),
            InternalTopics = c.Query<InternalTopicRule>("SELECT * FROM internal_topics ORDER BY id").ToList(),
            Neutral = c.Query<NeutralParticipantRule>("SELECT * FROM neutral_participants ORDER BY id").ToList(),
        };
    }

    private static List<ProjectRule> LoadProjects(IDbConnection c)
    {
        var projects = c.Query<ProjectRule>("SELECT * FROM project_rules ORDER BY id").ToList();
        var parties = c.Query<ProjectParty>("SELECT * FROM project_parties ORDER BY id").ToLookup(p => p.ProjectId);
        foreach (var p in projects) p.Parties = parties[p.Id].ToList();
        return projects;
    }

    public static string KindText(ProjectKind k) => k switch
    {
        ProjectKind.Recurring => "recurring",
        ProjectKind.OneOff => "oneoff",
        _ => "internal",
    };

    public static ProjectKind? ParseKind(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        "recurring" => ProjectKind.Recurring,
        "oneoff" or "one-off" or "one_off" => ProjectKind.OneOff,
        "internal" => ProjectKind.Internal,
        _ => null,
    };

    public void SaveRules(RuleSet rules)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        c.Execute("DELETE FROM internal_domains; DELETE FROM client_domains; DELETE FROM project_rules; DELETE FROM internal_topics; DELETE FROM neutral_participants;", transaction: tx);
        // Duplicates (same domain/pattern, any case) keep the first entry.
        c.Execute("INSERT OR IGNORE INTO neutral_participants(pattern,note) VALUES(@Pattern,@Note)",
            rules.Neutral.Where(r => !string.IsNullOrWhiteSpace(r.Pattern)), tx);
        c.Execute("INSERT OR IGNORE INTO internal_domains(domain) VALUES(@Domain)",
            rules.InternalDomains.Where(r => !string.IsNullOrWhiteSpace(r.Domain)), tx);
        c.Execute("INSERT OR IGNORE INTO client_domains(domain,client_name) VALUES(@Domain,@ClientName)",
            rules.ClientDomains.Where(r => !string.IsNullOrWhiteSpace(r.Domain)), tx);
        foreach (var pr in rules.Projects.Where(r => !string.IsNullOrWhiteSpace(r.ProjectName)))
        {
            var pid = c.ExecuteScalar<long?>("""
                INSERT OR IGNORE INTO project_rules(project_name,pattern,is_regex,client_name,kind,start_utc,end_utc,note)
                VALUES(@ProjectName,@Pattern,@IsRegex,@ClientName,@kind,@StartUtc,@EndUtc,@Note) RETURNING id
                """, new { pr.ProjectName, Pattern = pr.Pattern ?? "", pr.IsRegex, pr.ClientName, kind = KindText(pr.EffectiveKind),
                    pr.StartUtc, pr.EndUtc, pr.Note }, tx);
            if (pid is not { } id) continue;                         // duplicate of an earlier entry
            c.Execute("INSERT OR IGNORE INTO project_parties(project_id,pattern,role,name) VALUES(@id,@Pattern,@role,@Name)",
                pr.Parties.Where(x => !string.IsNullOrWhiteSpace(x.Pattern))
                    .Select(x => new { id, Pattern = x.Pattern.Trim().ToLowerInvariant(), role = PartyRoles.Normalize(x.Role), x.Name }), tx);
        }
        c.Execute("INSERT OR IGNORE INTO internal_topics(topic,keywords,folder_keywords) VALUES(@Topic,@Keywords,@FolderKeywords)",
            rules.InternalTopics.Where(r => !string.IsNullOrWhiteSpace(r.Topic)), tx);
        Audit(c, tx, "rules.save", "rules", "",
            $"internal={rules.InternalDomains.Count} client={rules.ClientDomains.Count} project={rules.Projects.Count} topics={rules.InternalTopics.Count} neutral={rules.Neutral.Count}");
        tx.Commit();
    }
}
