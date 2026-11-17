using System.Text.Json;
using MailVault.Core.Domain;

namespace MailVault.Core.Analysis;

public sealed record ValidatedAnalysis(string ProblemContext, string ProfessionalExchangeJson, IReadOnlyList<EmailAssessment> Assessments,
    IReadOnlyList<long> MissingEmailIds);

public sealed class AnalysisValidationException(string message) : Exception(message);

public static class AnalysisValidator
{
    public const string NotAssessedRationale = "Không được AI đánh giá — giữ lại mặc định (Not assessed by AI — kept by default).";

    /// <summary>
    /// Validates an analysis against the thread's email ids. Disposition is always recomputed from the score and the
    /// threshold. Emails the model skipped are kept (score 3) when <paramref name="allowMissing"/> is true.
    /// </summary>
    public static ValidatedAnalysis Validate(ThreadAnalysis a, IReadOnlyCollection<long> emailIds, int threshold, bool allowMissing)
    {
        if (string.IsNullOrWhiteSpace(a.ProblemContext))
            throw new AnalysisValidationException("ProblemContext is empty.");
        var ids = emailIds.ToHashSet();
        var result = new List<EmailAssessment>();
        foreach (var x in a.EmailAssessments)
        {
            if (!ids.Contains(x.EmailId) || result.Any(r => r.EmailId == x.EmailId)) continue;
            if (x.RetentionScore is < 1 or > 5)
                throw new AnalysisValidationException($"EmailId {x.EmailId}: RetentionScore {x.RetentionScore} is outside 1–5.");
            result.Add(new EmailAssessment
            {
                EmailId = x.EmailId,
                RetentionScore = x.RetentionScore,
                AiDisposition = x.RetentionScore >= threshold ? Disposition.Keep : Disposition.Delete,
                Rationale = (x.Rationale ?? "").Trim(),
            });
        }
        var missing = ids.Where(id => result.All(r => r.EmailId != id)).OrderBy(i => i).ToList();
        if (missing.Count > 0)
        {
            if (!allowMissing)
                throw new AnalysisValidationException($"Missing assessments for EmailId(s): {string.Join(", ", missing)}.");
            result.AddRange(missing.Select(id => new EmailAssessment
            {
                EmailId = id, RetentionScore = 3, AiDisposition = Disposition.Keep, // never auto-delete an email the model did not assess
                Rationale = NotAssessedRationale, Source = EmailAssessment.SourceDefaultMissing,
            }));
        }
        var bullets = a.ProfessionalExchange.Where(b => !string.IsNullOrWhiteSpace(b)).Select(b => b.Trim().TrimStart('-', '•', '*', ' ')).ToList();
        return new ValidatedAnalysis(a.ProblemContext.Trim(), JsonSerializer.Serialize(bullets), result, missing);
    }

    public static IReadOnlyList<string> ParseExchange(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? []; }
        catch (JsonException) { return [json]; }
    }
}
