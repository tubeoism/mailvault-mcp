namespace MailVault.Core.Domain;

public enum ThreadGroup { Unclassified = 0, Client = 1, Project = 2, Internal = 3 }

public enum Disposition { Keep, Delete }

/// <summary>NeedsUpdate = analysed before, then the thread gained emails: only those are sent to the AI, with the summary.</summary>
public enum AnalysisStatus { Pending = 0, Leased = 1, Done = 2, Failed = 3, Skipped = 4, NeedsUpdate = 5 }

/// <summary>A message as produced by an <see cref="Ingestion.IMailSource"/> (one physical copy in one source file).</summary>
public sealed class SourceMessage
{
    public required string SourceKey { get; init; }      // stable key inside the source (e.g. PST node id)
    public required string FolderPath { get; init; }
    public string? MessageClass { get; init; }
    public string? MessageId { get; init; }
    public string? InReplyTo { get; init; }
    public string? References { get; init; }
    public string? ConversationTopic { get; init; }
    public byte[]? ConversationIndex { get; init; }
    public string? SenderName { get; init; }
    public string? SenderAddress { get; init; }
    public IReadOnlyList<MailAddressInfo> To { get; init; } = [];
    public IReadOnlyList<MailAddressInfo> Cc { get; init; } = [];
    public IReadOnlyList<MailAddressInfo> Bcc { get; init; } = [];
    public string? Subject { get; init; }
    public DateTimeOffset? SentDate { get; init; }
    public string? BodyText { get; init; }
    public string? BodyHtml { get; init; }
    public IReadOnlyList<string> AttachmentNames { get; init; } = [];
    public string? TransportHeaders { get; init; }
}

public sealed record MailAddressInfo(string? Name, string? Address)
{
    public override string ToString() =>
        string.IsNullOrWhiteSpace(Name) || string.Equals(Name, Address, StringComparison.OrdinalIgnoreCase)
            ? Address ?? Name ?? ""
            : string.IsNullOrWhiteSpace(Address) ? Name! : $"{Name} <{Address}>";
}

/// <summary>Deduplicated email persisted in the state DB.</summary>
public sealed class EmailRecord
{
    public long Id { get; set; }
    public string ContentHash { get; set; } = "";
    public string? MessageId { get; set; }
    public string? InReplyTo { get; set; }
    public string? References { get; set; }
    public string? ConversationTopic { get; set; }
    public string? ConversationRoot { get; set; }   // hex of first 22 bytes of PR_CONVERSATION_INDEX
    public string? SenderName { get; set; }
    public string? SenderAddress { get; set; }
    public string ToList { get; set; } = "";
    public string CcList { get; set; } = "";
    public string BccList { get; set; } = "";
    public string Subject { get; set; } = "";
    public string NormalizedSubject { get; set; } = "";
    public DateTime? SentUtc { get; set; }
    public string FolderPath { get; set; } = "";
    public string AttachmentNames { get; set; } = "";
    public int AttachmentCount { get; set; }
    public string BodyText { get; set; } = "";
    public string BodyDelta { get; set; } = "";
    /// <summary>LENGTH(BodyDelta) + LENGTH(Subject), stored so statistics never need to read bodies.</summary>
    public int TextLen { get; set; }
    public string? EmlPath { get; set; }
    public long? ThreadId { get; set; }

    public IEnumerable<string> ParticipantAddresses()
    {
        if (!string.IsNullOrWhiteSpace(SenderAddress)) yield return SenderAddress!;
        foreach (var a in AddressParser.ExtractAddresses(ToList)) yield return a;
        foreach (var a in AddressParser.ExtractAddresses(CcList)) yield return a;
        foreach (var a in AddressParser.ExtractAddresses(BccList)) yield return a;
    }
}

public sealed class ThreadRecord
{
    public long Id { get; set; }
    public string Subject { get; set; } = "";
    public DateTime? FirstSentUtc { get; set; }
    public DateTime? LastSentUtc { get; set; }
    public int EmailCount { get; set; }
    public ThreadGroup Group { get; set; }
    public string? ClientName { get; set; }
    public string? ProjectName { get; set; }
    public string? InternalTopic { get; set; }
    public AnalysisStatus AnalysisStatus { get; set; }
    public string? ProblemContext { get; set; }
    public string? ProfessionalExchangeJson { get; set; }
    public string? AnalysisModel { get; set; }
    public string? AnalysisError { get; set; }
    public string? PromptVersion { get; set; }
    public bool Truncated { get; set; }
    public int AnalyzedEmailCount { get; set; }
    public ProjectKind? ProjectKind { get; set; }
    /// <summary>Manual classification (wins over the rules); null = classified by the rules.</summary>
    public ThreadGroup? ClassOverrideGroup { get; set; }
    public string? ClassOverrideNote { get; set; }
    public bool IsManuallyClassified => ClassOverrideGroup is not null;

    /// <summary>Folder for client threads that match no project of that client.</summary>
    public const string GeneralFolder = "Chung";

    public string EntityName => Group switch
    {
        ThreadGroup.Client => ClientName ?? "Unknown Client",
        ThreadGroup.Project => ProjectLabel,
        ThreadGroup.Internal => InternalTopic ?? Classification.ThreadClassifier.DefaultInternalTopic,
        _ => "Unclassified",
    };

    /// <summary>One-off engagements carry their client in the name: "DD - Project Phoenix (KH: Omega)".</summary>
    public string ProjectLabel =>
        ProjectKind == Domain.ProjectKind.OneOff && !string.IsNullOrWhiteSpace(ClientName)
            ? $"{ProjectName ?? "Unknown Project"} (KH: {ClientName})"
            : ProjectName ?? "Unknown Project";

    /// <summary>
    /// Folder levels below the group: CLIENT → [client, project | "Chung"]; PROJECT → [project (KH: client)];
    /// INTERNAL → [topic].
    /// </summary>
    public IReadOnlyList<string> EntityFolders => Group switch
    {
        ThreadGroup.Client => [ClientName ?? "Unknown Client", string.IsNullOrWhiteSpace(ProjectName) ? GeneralFolder : ProjectName],
        _ => [EntityName],
    };
}

public sealed class EmailAssessment
{
    public long EmailId { get; set; }
    public int RetentionScore { get; set; }
    public Disposition AiDisposition { get; set; }
    public string Rationale { get; set; } = "";
    public Disposition? OverrideDisposition { get; set; }
    public DateTime? OverrideUtc { get; set; }
    /// <summary>"ai" = scored by the model; "default_missing" = the model skipped it, kept by default (review manually).</summary>
    public string Source { get; set; } = SourceAi;
    public string? Model { get; set; }
    public string? PromptVersion { get; set; }
    public DateTime? AssessedUtc { get; set; }
    /// <summary>Decision of a retention rule (always keep / always delete), when one matches; see <see cref="RuleId"/>.</summary>
    public Disposition? RuleDisposition { get; set; }
    public long? RuleId { get; set; }
    /// <summary>Manual override, else a retention rule, else the AI score against the threshold.</summary>
    public Disposition EffectiveDisposition => OverrideDisposition ?? RuleDisposition ?? AiDisposition;
    public bool IsDefaultKeep => Source == SourceDefaultMissing;

    public const string SourceAi = "ai";
    public const string SourceDefaultMissing = "default_missing";
    /// <summary>Decided by an "always delete" retention rule before any AI scoring (score 0; never sent to the AI).</summary>
    public const string SourceRule = "rule";
    /// <summary>
    /// An AI score queued for re-scoring (reanalyze_threads): it still decides KEEP/DELETE until the new score replaces it,
    /// but counts as unassessed, so every part of a long thread is sent again.
    /// </summary>
    public const string SourceStale = "stale";

    /// <summary>SQL: an assessment row <c>a</c> that counts as assessed (not waiting for a re-score).</summary>
    public const string AssessedSql = "a.source<>'stale'";
}

// ---------- Rules ----------
public sealed class InternalDomainRule { public long Id { get; set; } public string Domain { get; set; } = ""; }

public sealed class ClientDomainRule
{
    public long Id { get; set; }
    /// <summary>A domain (abc.com.vn, also matches sub-domains) or a full address (ke.toan.abc@gmail.com).</summary>
    public string Domain { get; set; } = "";
    public string ClientName { get; set; } = "";
}

/// <summary>
/// Internal = firm-only work (all participants internal); Recurring = an engagement for a regular client, filed under
/// CLIENT/&lt;client&gt;/&lt;project&gt;; OneOff = a one-time engagement (M&amp;A, due diligence…) with its own parties, filed
/// under PROJECT/&lt;project&gt; whatever the participants.
/// </summary>
public enum ProjectKind { Internal = 0, Recurring = 1, OneOff = 2 }

public static class PartyRoles
{
    public const string Client = "client", Target = "target", Advisor = "advisor", Counterparty = "counterparty", Other = "other";
    public static readonly string[] All = [Client, Target, Advisor, Counterparty, Other];
    public static string Normalize(string? role) =>
        All.FirstOrDefault(r => string.Equals(r, role?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? Other;
}

/// <summary>An external party of one project (domain or address): it counts for that project only, within its period.</summary>
public sealed class ProjectParty
{
    public long Id { get; set; }
    public long ProjectId { get; set; }
    public string Pattern { get; set; } = "";
    public string Role { get; set; } = PartyRoles.Other;
    public string? Name { get; set; }
}

public sealed class ProjectRule
{
    /// <summary>Days before the start / after the end of a project during which its parties still match.</summary>
    public const int LeadDays = 30, TailDays = 90;

    public long Id { get; set; }
    public string ProjectName { get; set; } = "";
    /// <summary>Comma/semicolon separated keywords, or a regex when <see cref="IsRegex"/>. May be empty when parties identify the project.</summary>
    public string Pattern { get; set; } = "";
    public bool IsRegex { get; set; }
    public string? ClientName { get; set; }   // recurring: the client it belongs to; one-off: the engagement client
    public ProjectKind Kind { get; set; }
    public DateTime? StartUtc { get; set; }
    public DateTime? EndUtc { get; set; }
    public string? Note { get; set; }
    public List<ProjectParty> Parties { get; set; } = [];

    /// <summary>A project given a client but no kind (older templates, quick entry) is that client's recurring project.</summary>
    public ProjectKind EffectiveKind => Kind == ProjectKind.Internal && !string.IsNullOrWhiteSpace(ClientName) ? ProjectKind.Recurring : Kind;

    /// <summary>True when a thread spanning [first, last] overlaps the project period (with lead/tail days). No period = always.</summary>
    public bool InPeriod(DateTime? first, DateTime? last)
    {
        if (StartUtc is null && EndUtc is null) return true;
        if (first is null && last is null) return false;
        var f = first ?? last!.Value;
        var l = last ?? first!.Value;
        if (StartUtc is { } s && l < s.AddDays(-LeadDays)) return false;
        if (EndUtc is { } e && f > e.AddDays(TailDays)) return false;
        return true;
    }

    /// <summary>Days between the thread and the project period (0 when inside); used to break ties.</summary>
    public double Distance(DateTime? first, DateTime? last)
    {
        var d = first ?? last;
        if (d is null) return double.MaxValue;
        if (StartUtc is { } s && d < s) return (s - d.Value).TotalDays;
        if (EndUtc is { } e && d > e) return (d.Value - e).TotalDays;
        return 0;
    }
}

public sealed class InternalTopicRule
{
    public long Id { get; set; }
    public string Topic { get; set; } = "";
    public string Keywords { get; set; } = "";       // subject/body keywords
    public string FolderKeywords { get; set; } = ""; // folder-path keywords
}

/// <summary>
/// Neutral participant (domain or full address): auditors, vendors, scanners, newsletters… Ignored when deciding whether
/// a thread is all-internal, so it does not block the PROJECT group.
/// </summary>
public sealed class NeutralParticipantRule
{
    public long Id { get; set; }
    public string Pattern { get; set; } = "";
    public string? Note { get; set; }
}

public sealed class RuleSet
{
    public List<InternalDomainRule> InternalDomains { get; init; } = [];
    public List<ClientDomainRule> ClientDomains { get; init; } = [];
    public List<ProjectRule> Projects { get; init; } = [];
    public List<InternalTopicRule> InternalTopics { get; init; } = [];
    public List<NeutralParticipantRule> Neutral { get; init; } = [];
}
