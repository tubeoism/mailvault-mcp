using System.ComponentModel;
using System.Text.Json.Serialization;

namespace PstDistill.Core.Analysis;

/// <summary>Structured output contract shared by the IChatClient analyzer and the MCP/CLI bridge.</summary>
public sealed class ThreadAnalysis
{
    [Description("Objective summary of the business/technical issue driving the thread, in the thread's primary language.")]
    [JsonPropertyName("ProblemContext")]
    public string ProblemContext { get; set; } = "";

    [Description("Bullet points of substantive technical, operational, financial or contractual facts and decisions. No personal evaluations, interpersonal friction, emotions or pleasantries.")]
    [JsonPropertyName("ProfessionalExchange")]
    public List<string> ProfessionalExchange { get; set; } = [];

    [Description("One assessment for every email in the thread, identified by EmailId.")]
    [JsonPropertyName("EmailAssessments")]
    public List<EmailAssessmentDto> EmailAssessments { get; set; } = [];
}

public sealed class EmailAssessmentDto
{
    [Description("The EmailId exactly as given in the input.")]
    [JsonPropertyName("EmailId")]
    public long EmailId { get; set; }

    [Description("Retention score 1-5 according to the rubric.")]
    [JsonPropertyName("RetentionScore")]
    public int RetentionScore { get; set; }

    [Description("KEEP or DELETE.")]
    [JsonPropertyName("Disposition")]
    public string Disposition { get; set; } = "";

    [Description("One objective sentence justifying the score.")]
    [JsonPropertyName("Rationale")]
    public string Rationale { get; set; } = "";
}
