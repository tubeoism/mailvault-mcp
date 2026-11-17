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

    public string EntityName => Group switch
    {
        ThreadGroup.Client => ClientName ?? "Unknown Client",
        ThreadGroup.Project => ProjectName ?? "Unknown Project",
        ThreadGroup.Internal => InternalTopic ?? Classification.ThreadClassifier.DefaultInternalTopic,
        _ => "Unclassified",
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
    public Disposition EffectiveDisposition => OverrideDisposition ?? AiDisposition;
    public bool IsDefaultKeep => Source == SourceDefaultMissing;

    public const string SourceAi = "ai";
    public const string SourceDefaultMissing = "default_missing";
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

public sealed class ProjectRule
{
    public long Id { get; set; }
    public string ProjectName { get; set; } = "";
    /// <summary>Comma/semicolon separated keywords, or a regex when <see cref="IsRegex"/>.</summary>
    public string Pattern { get; set; } = "";
    public bool IsRegex { get; set; }
    public string? ClientName { get; set; }   // optional: limit to a client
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
