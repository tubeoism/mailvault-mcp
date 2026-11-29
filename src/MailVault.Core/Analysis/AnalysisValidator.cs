using System.Text.Json;
using MailVault.Core.Domain;

namespace MailVault.Core.Analysis;

public sealed record ValidatedAnalysis(string ProblemContext, string ProfessionalExchangeJson, IReadOnlyList<EmailAssessment> Assessments,
    IReadOnlyList<long> MissingEmailIds);

public sealed class AnalysisValidationException(string message) : Exception(message);

public static class AnalysisValidator
{
    /// <summary>Rationale of assessments stored before v0.8, when skipped emails were kept by default (no longer written).</summary>
    public const string NotAssessedRationale = "Không được AI đánh giá — giữ lại mặc định (Not assessed by AI — kept by default).";

    /// <summary>
    /// Validates an analysis against the emails it must assess (<paramref name="emailIds"/>). Disposition is always recomputed
    /// from the score and the threshold. An EmailId outside the thread (<paramref name="threadEmailIds"/>, default: the
    /// requested ids) is an error, so a garbled submission saves nothing. Ids of the thread that were not requested (already
    /// scored) are ignored. Emails the model skipped are only reported when <paramref name="allowMissing"/> is true: nothing is
    /// stored for them, so the thread stays open for them (an AI score is never invented).
    /// </summary>
    public static ValidatedAnalysis Validate(ThreadAnalysis a, IReadOnlyCollection<long> emailIds, int threshold, bool allowMissing,
        IReadOnlyCollection<long>? threadEmailIds = null)
    {
        if (string.IsNullOrWhiteSpace(a.ProblemContext))
            throw new AnalysisValidationException("ProblemContext is empty.");
        var ids = emailIds.ToHashSet();
        var thread = threadEmailIds?.ToHashSet() ?? ids;
        var unknown = a.EmailAssessments.Select(x => x.EmailId).Where(id => !ids.Contains(id) && !thread.Contains(id)).Distinct().ToList();
        if (unknown.Count > 0)
            throw new AnalysisValidationException(
                $"EmailId(s) {string.Join(", ", unknown)} are not in this thread; nothing was saved. Assess exactly the EmailIds listed in the claim " +
                $"({string.Join(", ", ids.Order())}) and submit again.");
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
        if (missing.Count > 0 && (!allowMissing || result.Count == 0))
            throw new AnalysisValidationException($"Missing assessments for EmailId(s): {string.Join(", ", missing)}.");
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
