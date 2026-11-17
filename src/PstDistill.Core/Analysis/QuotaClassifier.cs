using System.Net;

namespace PstDistill.Core.Analysis;

/// <summary>
/// Classifies provider errors (Anthropic SDK, OpenAI/System.ClientModel, Ollama/HttpClient) into
/// "temporarily rate-limited / overloaded" (wait and retry) and "quota exhausted" (stop the run, keep progress).
/// </summary>
public static class QuotaClassifier
{
    private static readonly string[] RateLimitHints =
        ["rate limit", "rate_limit", "ratelimit", "too many requests", "overloaded", "overloaded_error", "try again later"];

    private static readonly string[] HardQuotaHints =
        ["credit balance is too low", "insufficient_quota", "exceeded your current quota", "billing", "usage limit", "spend limit", "quota exceeded"];

    public static bool IsRateLimit(Exception ex) => Walk(ex).Any(e =>
        e.GetType().Name.Contains("RateLimit", StringComparison.OrdinalIgnoreCase)
        || e.GetType().Name.Contains("Overloaded", StringComparison.OrdinalIgnoreCase)
        || StatusOf(e) is 429 or 503 or 529
        || RateLimitHints.Any(h => e.Message.Contains(h, StringComparison.OrdinalIgnoreCase)));

    public static bool IsHardQuota(Exception ex) => Walk(ex).Any(e =>
        HardQuotaHints.Any(h => e.Message.Contains(h, StringComparison.OrdinalIgnoreCase)));

    private static IEnumerable<Exception> Walk(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException) yield return e;
        if (ex is AggregateException agg) foreach (var i in agg.InnerExceptions) yield return i;
    }

    /// <summary>HTTP status from HttpRequestException, System.ClientModel.ClientResultException (Status) or SDK exceptions (StatusCode).</summary>
    internal static int? StatusOf(Exception e)
    {
        if (e is HttpRequestException { StatusCode: { } sc }) return (int)sc;
        foreach (var name in new[] { "Status", "StatusCode" })
        {
            var p = e.GetType().GetProperty(name);
            if (p is null) continue;
            var v = p.GetValue(e);
            if (v is int i) return i;
            if (v is HttpStatusCode h) return (int)h;
        }
        return null;
    }
}
