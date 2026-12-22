using System.Globalization;
using System.Text;
using MailVault.Core.Domain;
using MailVault.Core.Text;

namespace MailVault.Core.Analysis;

/// <param name="EmailIds">The emails the model must assess with this prompt.</param>
public sealed record PromptBuild(string Text, IReadOnlyList<long> EmailIds, bool Incremental, bool Truncated);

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
        {levels}
           Disposition: "KEEP" if RetentionScore >= {threshold}, otherwise "DELETE".
           Rationale: one objective sentence.

        Judge each email by its own content and by whether later emails supersede it. An email carrying an attachment
        that is a deliverable, signed document, invoice, contract or filing should score at least 4 unless clearly superseded.
        {extra}Respond only with the JSON object required by the schema.
        """;

    /// <summary>Built-in meaning of each score (index 0 = score 1 … index 4 = score 5).</summary>
    public static readonly IReadOnlyList<string> DefaultLevels =
    [
        "Noise/redundant: \"OK\", \"Noted\", \"Thanks\", scheduling logistics, out-of-office auto-replies, newsletters/notifications with no thread-specific content, or content 100% superseded.",
        "Low value: routine status pings, minor clarifications, drafts superseded later in the thread.",
        "Moderate value: useful operational context or working progress not superseded by later messages.",
        "High value: substantive technical/tax/accounting analysis, key business or architectural decisions, scope changes.",
        "Critical artifact: final deliverables, formal approvals/sign-offs, financial or contractual commitments, audit/legal evidence, filings submitted to authorities.",
    ];

    public static string BuildSystemPrompt(int threshold) => BuildSystemPrompt(threshold, AnalysisRubric.Default);

    /// <summary>The system prompt with the workspace's own wording of the five levels and its extra criteria, if any.</summary>
    public static string BuildSystemPrompt(int threshold, AnalysisRubric rubric)
    {
        var levels = string.Join("\n", Enumerable.Range(1, 5).Reverse().Select(score => $"     {score} = {rubric.Level(score)}"));
        var extra = string.IsNullOrWhiteSpace(rubric.Extra)
            ? ""
            : "Additional criteria set by the archive owner (apply them when scoring):\n" + rubric.Extra.Trim() + "\n";
        return SystemPrompt
            .Replace("{threshold}", threshold.ToString(CultureInfo.InvariantCulture))
            .Replace("{levels}", levels)
            .Replace("{extra}", extra);
    }

    /// <summary>
    /// Version stored with an analysis: <see cref="Version"/>, plus a short hash of the custom criteria when the workspace
    /// has changed the rubric, so threads scored under other criteria can be found (and re-scored on request).
    /// </summary>
    public static string EffectiveVersion(AnalysisRubric rubric) => rubric.IsDefault ? Version : $"{Version}+r{rubric.Hash}";

    /// <summary>
    /// Version of the rubric/prompt. Stored with every analysis so threads scored under an older rubric can be found.
    /// Bump it whenever <see cref="SystemPrompt"/> or the prompt layout changes meaningfully.
    /// </summary>
    public const string Version = "2026.11-1";

    /// <summary>Max characters per thread prompt (~100k tokens). Longer threads are truncated per email, with a marker.</summary>
    public const int DefaultMaxChars = 400_000;

    /// <summary>To/Cc shown per email. A prompt that must be cut switches to compact headers (see <see cref="Build"/>).</summary>
    private const int ListChars = 600, CompactToChars = 80, CompactAttachmentChars = 120;

    /// <summary>Smallest share of body text kept per email when a prompt is cut to fit.</summary>
    public const int MinEmailChars = 200;

    /// <summary>Emails before the first new one shown (shortened) as context in an incremental update.</summary>
    public const int ContextEmails = 2;
    private const int ContextBodyChars = 1_500;

    public static string BuildUserPrompt(ThreadRecord thread, IReadOnlyList<EmailRecord> emails, int maxChars = DefaultMaxChars) =>
        Build(thread, emails, null, maxChars).Text;

    /// <summary>
    /// Builds the user prompt. With <paramref name="targetIds"/> covering only part of the thread (the thread was analysed
    /// before and gained emails), the prompt carries the previous summary, a little context and the new emails only;
    /// the model is asked to assess exactly those and to update the summary for the whole thread. A thread not summarised
    /// yet gets a subset too when it is longer than one part or when retention rules decided some of its emails
    /// (<paramref name="omittedByRule"/>, never shown to the model).
    /// </summary>
    public static PromptBuild Build(ThreadRecord thread, IReadOnlyList<EmailRecord> emails, IReadOnlyCollection<long>? targetIds,
        int maxChars = DefaultMaxChars, int omittedByRule = 0)
    {
        var targets = targetIds is null ? null : targetIds.ToHashSet();
        bool subset = targets is not null && targets.Count < emails.Count;
        bool incremental = subset && thread.ProblemContext is not null;
        var toAssess = subset ? emails.Where(e => targets!.Contains(e.Id)).ToList() : emails.ToList();

        var bodies = toAssess.Select(e => BodyFor(e, e.Id == emails[0].Id)).ToList();
        int total = bodies.Sum(b => b.Length);
        // maxChars bounds the whole prompt: the headers of each email count too. When the bodies do not fit, the headers
        // become compact (To shortened, Cc dropped, the subject only when it changes, attachment names shortened), then
        // every body gets an equal share of what is left.
        var showSubject = toAssess.Select((e, i) => i == 0 || !string.Equals(e.Subject, toAssess[i - 1].Subject, StringComparison.Ordinal)).ToList();
        int Sender(EmailRecord e) => (e.SenderName?.Length ?? 0) + (e.SenderAddress?.Length ?? 0) + 3;
        int fullOverhead = 600 + toAssess.Sum(e => 120 + Math.Min(e.ToList.Length, ListChars) + Math.Min(e.CcList.Length, ListChars)
                                                   + e.Subject.Length + e.AttachmentNames.Length + Sender(e));
        bool compact = total + fullOverhead > maxChars;
        int overhead = !compact ? fullOverhead : 600 + toAssess.Select((e, i) => 95 + Math.Min(e.ToList.Length, CompactToChars) + Sender(e)
                                                   + (showSubject[i] ? e.Subject.Length + 10 : 0) + Math.Min(e.AttachmentNames.Length, CompactAttachmentChars)).Sum();
        int bodyBudget = maxChars - overhead;
        int perEmailCap = total > bodyBudget ? Math.Max(MinEmailChars, bodyBudget / Math.Max(1, toAssess.Count)) : int.MaxValue;
        bool truncated = compact;

        var sb = new StringBuilder();
        sb.Append("Thread subject: ").AppendLine(UntrustedText.Line(thread.Subject));
        sb.Append("Classification: ").Append(thread.Group.ToString().ToUpperInvariant()).Append(" / ").AppendLine(UntrustedText.Line(thread.EntityName));
        sb.Append("Email count: ").AppendLine(emails.Count.ToString(CultureInfo.InvariantCulture));
        sb.AppendLine();

        if (incremental)
        {
            sb.AppendLine("INCREMENTAL UPDATE: this thread was analysed before and new emails have been added since.");
            sb.Append("Assess ONLY these EmailIds (exactly one entry each): ")
              .AppendLine(string.Join(", ", toAssess.Select(e => e.Id.ToString(CultureInfo.InvariantCulture))));
            sb.AppendLine("Then return ProblemContext and ProfessionalExchange updated to cover the WHOLE thread (previous summary + new emails).");
            sb.AppendLine();
            sb.AppendLine("--- Previous ProblemContext ---");
            sb.AppendLine(UntrustedText.Neutralize(thread.ProblemContext ?? ""));   // written by an AI that had read the emails
            var bullets = AnalysisValidator.ParseExchange(thread.ProfessionalExchangeJson);
            if (bullets.Count > 0)
            {
                sb.AppendLine("--- Previous ProfessionalExchange ---");
                foreach (var b in bullets) sb.Append("- ").AppendLine(UntrustedText.Neutralize(b));
            }
            sb.AppendLine();
            var firstNew = emails.ToList().FindIndex(e => targets!.Contains(e.Id));
            var context = emails.Take(Math.Max(0, firstNew)).Where(e => !targets!.Contains(e.Id)).TakeLast(ContextEmails).ToList();
            if (context.Count > 0)
            {
                sb.AppendLine("--- Earlier emails, for context only (already assessed — do NOT include them in EmailAssessments) ---");
                foreach (var e in context)
                {
                    sb.Append("[context] ").Append(e.SentUtc?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "unknown")
                      .Append(" — ").AppendLine(FormatSender(e));
                    sb.AppendLine(UntrustedText.Neutralize(TextNormalizer.Truncate(e.BodyDelta ?? "", ContextBodyChars)));
                    sb.AppendLine();
                }
            }
            sb.AppendLine("--- New emails to assess ---");
            sb.AppendLine();
        }
        else if (subset)
        {
            var rest = emails.Count - toAssess.Count - omittedByRule;
            if (rest > 0)
                sb.Append("LONG THREAD, PART 1: only the first ").Append(toAssess.Count).Append(" emails to assess are below; ")
                  .Append(rest).AppendLine(" later email(s) come in the next part, which will update your summary.");
            sb.Append("Assess ONLY these EmailIds (exactly one entry each): ")
              .AppendLine(string.Join(", ", toAssess.Select(e => e.Id.ToString(CultureInfo.InvariantCulture))));
            sb.AppendLine(rest > 0
                ? "Write ProblemContext and ProfessionalExchange for what these emails show."
                : "Write ProblemContext and ProfessionalExchange for the whole thread.");
            sb.AppendLine();
        }
        if (omittedByRule > 0)
        {
            sb.Append("Note: ").Append(omittedByRule).AppendLine(" email(s) of this thread were decided by the owner's retention rules " +
                "(e.g. automatic notifications) and are not shown; do not assess them.");
            sb.AppendLine();
        }

        for (int i = 0; i < toAssess.Count; i++)
        {
            var e = toAssess[i];
            var body = bodies[i];
            if (body.Length > perEmailCap)
            {
                body = body[..perEmailCap] + "\n[… nội dung bị cắt bớt / truncated …]";
                truncated = true;
            }
            sb.Append("=== EmailId: ").Append(e.Id).AppendLine(" ===");
            sb.Append("Date (UTC): ").AppendLine(e.SentUtc?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "unknown");
            sb.Append("From: ").AppendLine(FormatSender(e));
            if (e.ToList.Length > 0) sb.Append("To: ").AppendLine(TextNormalizer.Truncate(UntrustedText.Line(e.ToList), compact ? CompactToChars : ListChars));
            if (e.CcList.Length > 0 && !compact) sb.Append("Cc: ").AppendLine(TextNormalizer.Truncate(UntrustedText.Line(e.CcList), ListChars));
            if (!compact || showSubject[i]) sb.Append("Subject: ").AppendLine(UntrustedText.Line(e.Subject));
            if (e.AttachmentNames.Length > 0)
            {
                var names = UntrustedText.Line(e.AttachmentNames);
                sb.Append("Attachments: ").AppendLine(compact ? TextNormalizer.Truncate(names, CompactAttachmentChars) : names);
            }
            sb.AppendLine("Body:");
            sb.AppendLine(body.Length == 0 ? "(no new content)" : body);
            sb.AppendLine();
        }
        return new PromptBuild(sb.ToString(), toAssess.Select(e => e.Id).ToList(), incremental, truncated);
    }

    /// <summary>A first email shorter than this may be a mere forward: its forwarded part is shown too.</summary>
    internal const int ShortBodyChars = 400;

    /// <summary>
    /// The quote-stripped delta; for the first email of a thread that is mostly a forward, the forwarded content is
    /// included (truncated) because it is not present anywhere else in the thread.
    /// </summary>
    internal static string BodyFor(EmailRecord e, bool isFirst)
    {
        // Repository.GetThreadEmailsForPrompt loads BodyText only under this condition
        var delta = UntrustedText.Neutralize(e.BodyDelta ?? "");
        if (isFirst && delta.Length < ShortBodyChars && SubjectNormalizer.IsReplyOrForward(e.Subject))
        {
            var tail = QuoteStripper.Strip(e.BodyText).QuotedTail;
            if (tail.Length > 0)
                delta = (delta + "\n\n[Forwarded/quoted content]\n" + UntrustedText.Neutralize(TextNormalizer.Truncate(tail, 6_000))).Trim();
        }
        return delta;
    }

    internal static string FormatSender(EmailRecord e) => UntrustedText.Line(
        string.IsNullOrWhiteSpace(e.SenderAddress) ? e.SenderName ?? "unknown"
        : string.IsNullOrWhiteSpace(e.SenderName) ? e.SenderAddress! : $"{e.SenderName} <{e.SenderAddress}>");

    /// <summary>Rough token estimate (≈ 4 chars/token for mixed Vietnamese/English text).</summary>
    public static long EstimateTokens(long chars) => (long)Math.Ceiling(chars / 3.5);
}
