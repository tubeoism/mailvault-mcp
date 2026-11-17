using System.Globalization;
using System.Text;
using PstDistill.Core.Domain;
using PstDistill.Core.Text;

namespace PstDistill.Core.Analysis;

public static class AnalysisPrompt
{
    public const string SystemPrompt = """
        You are a records-retention analyst for a professional services firm (tax, accounting, audit, legal advisory).
        You receive one email conversation (thread) in chronological order. Quoted reply text and signatures have
        already been removed, so each email shows only its own new content. Emails are written in Vietnamese and/or English.

        Produce:
        1. ProblemContext — an objective summary (2–5 sentences) of the business or technical issue that drives the thread.
           Write it in the thread's primary language (Vietnamese if most content is Vietnamese, otherwise English).
        2. ProfessionalExchange — bullet points (same language) of the substantive technical, operational, financial or
           contractual facts, figures, deadlines and decisions. Strictly omit personal evaluations, interpersonal friction,
           emotional remarks and social pleasantries.
        3. EmailAssessments — exactly one entry per EmailId in the input, with:
           RetentionScore:
             5 = Critical artifact: final deliverables, formal approvals/sign-offs, financial or contractual commitments,
                 audit/legal evidence, filings submitted to authorities.
             4 = High value: substantive technical/tax/accounting analysis, key business or architectural decisions, scope changes.
             3 = Moderate value: useful operational context or working progress not superseded by later messages.
             2 = Low value: routine status pings, minor clarifications, drafts superseded later in the thread.
             1 = Noise/redundant: "OK", "Noted", "Thanks", scheduling logistics, out-of-office auto-replies,
                 newsletters/notifications with no thread-specific content, or content 100% superseded.
           Disposition: "KEEP" if RetentionScore >= {threshold}, otherwise "DELETE".
           Rationale: one objective sentence.

        Judge each email by its own content and by whether later emails supersede it. An email carrying an attachment
        that is a deliverable, signed document, invoice, contract or filing should score at least 4 unless clearly superseded.
        Respond only with the JSON object required by the schema.
        """;

    public static string BuildSystemPrompt(int threshold) => SystemPrompt.Replace("{threshold}", threshold.ToString(CultureInfo.InvariantCulture));

    /// <summary>Max characters per thread prompt (~100k tokens). Longer threads are truncated per email, with a marker.</summary>
    public const int DefaultMaxChars = 400_000;

    public static string BuildUserPrompt(ThreadRecord thread, IReadOnlyList<EmailRecord> emails, int maxChars = DefaultMaxChars)
    {
        var bodies = emails.Select((e, i) => BodyFor(e, i == 0)).ToList();
        int total = bodies.Sum(b => b.Length);
        int perEmailCap = total > maxChars ? Math.Max(1_000, maxChars / Math.Max(1, emails.Count)) : int.MaxValue;

        var sb = new StringBuilder();
        sb.Append("Thread subject: ").AppendLine(thread.Subject);
        sb.Append("Classification: ").Append(thread.Group.ToString().ToUpperInvariant()).Append(" / ").AppendLine(thread.EntityName);
        sb.Append("Email count: ").AppendLine(emails.Count.ToString(CultureInfo.InvariantCulture));
        sb.AppendLine();
        for (int i = 0; i < emails.Count; i++)
        {
            var e = emails[i];
            var body = bodies[i];
            if (body.Length > perEmailCap) body = body[..perEmailCap] + "\n[… nội dung bị cắt bớt / truncated …]";
            sb.Append("=== EmailId: ").Append(e.Id).AppendLine(" ===");
            sb.Append("Date (UTC): ").AppendLine(e.SentUtc?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "unknown");
            sb.Append("From: ").AppendLine(FormatSender(e));
            if (e.ToList.Length > 0) sb.Append("To: ").AppendLine(TextNormalizer.Truncate(e.ToList, 600));
            if (e.CcList.Length > 0) sb.Append("Cc: ").AppendLine(TextNormalizer.Truncate(e.CcList, 600));
            sb.Append("Subject: ").AppendLine(e.Subject);
            if (e.AttachmentNames.Length > 0) sb.Append("Attachments: ").AppendLine(e.AttachmentNames);
            sb.AppendLine("Body:");
            sb.AppendLine(body.Length == 0 ? "(no new content)" : body);
            sb.AppendLine();
        }
        return sb.ToString();
    }

    /// <summary>
    /// The quote-stripped delta; for the first email of a thread that is mostly a forward, the forwarded content is
    /// included (truncated) because it is not present anywhere else in the thread.
    /// </summary>
    internal static string BodyFor(EmailRecord e, bool isFirst)
    {
        var delta = e.BodyDelta ?? "";
        if (isFirst && delta.Length < 400 && SubjectNormalizer.IsReplyOrForward(e.Subject))
        {
            var tail = QuoteStripper.Strip(e.BodyText).QuotedTail;
            if (tail.Length > 0)
                delta = (delta + "\n\n[Forwarded/quoted content]\n" + TextNormalizer.Truncate(tail, 6_000)).Trim();
        }
        return delta;
    }

    private static string FormatSender(EmailRecord e) =>
        string.IsNullOrWhiteSpace(e.SenderAddress) ? e.SenderName ?? "unknown"
        : string.IsNullOrWhiteSpace(e.SenderName) ? e.SenderAddress! : $"{e.SenderName} <{e.SenderAddress}>";

    /// <summary>Rough token estimate (≈ 4 chars/token for mixed Vietnamese/English text).</summary>
    public static long EstimateTokens(long chars) => (long)Math.Ceiling(chars / 3.5);
}
