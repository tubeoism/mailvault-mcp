using System.ComponentModel;
using System.Text.Json.Serialization;

namespace MailVault.Core.Analysis;

/// <summary>Structured output contract shared by the IChatClient analyzer and the MCP/CLI bridge.</summary>
public sealed class ThreadAnalysis
{
    [Description("The issue driving the thread, in its primary language.")]
    [JsonPropertyName("ProblemContext")]
    public string ProblemContext { get; set; } = "";

    [Description("Substantive facts and decisions; nothing personal.")]
    [JsonPropertyName("ProfessionalExchange")]
    public List<string> ProfessionalExchange { get; set; } = [];

    [Description("One for every EmailId asked.")]
    [JsonPropertyName("EmailAssessments")]
    public List<EmailAssessmentDto> EmailAssessments { get; set; } = [];

    [Description("Only when the instructions ask for it and at least one email is kept; omit for an INCREMENTAL UPDATE or a TRUNCATED prompt.")]
    [JsonPropertyName("Insight")]
    public Knowledge.ThreadInsight? Insight { get; set; }
}

public sealed class EmailAssessmentDto
{
    [JsonPropertyName("EmailId")]
    public long EmailId { get; set; }

    [Description("1-5 by the rubric.")]
    [JsonPropertyName("RetentionScore")]
    public int RetentionScore { get; set; }

    [Description("KEEP or DELETE.")]
    [JsonPropertyName("Disposition")]
    public string Disposition { get; set; } = "";

    [Description("One objective sentence.")]
    [JsonPropertyName("Rationale")]
    public string Rationale { get; set; } = "";
}
