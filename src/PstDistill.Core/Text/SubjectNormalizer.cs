using System.Text.RegularExpressions;

namespace PstDistill.Core.Text;

public static partial class SubjectNormalizer
{
    // Reply/forward prefixes: English, Vietnamese (TL = trả lời, TR/CT = chuyển tiếp), German, French, etc.
    [GeneratedRegex(
        @"^\s*(?:(?:re|fw|fwd|aw|wg|tr|tl|ct|sv|vs|rv|antw|rif|odp|trả\s*lời|tra\s*loi|chuyển\s*tiếp|chuyen\s*tiep|phản\s*hồi)\s*(?:\[\d+\]|\(\d+\))?\s*[:：]\s*|\[(?:external|ext|bên ngoài|spam)\]\s*)+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PrefixRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Ws();

    /// <summary>Removes reply/forward prefixes and normalises case/whitespace.</summary>
    public static string Normalize(string? subject)
    {
        var s = TextNormalizer.Nfc(subject);
        string prev;
        do
        {
            prev = s;
            s = PrefixRegex().Replace(s, "");
        } while (s != prev);
        return Ws().Replace(s, " ").Trim().ToLowerInvariant();
    }

    public static bool IsReplyOrForward(string? subject) =>
        !string.IsNullOrEmpty(subject) && PrefixRegex().IsMatch(TextNormalizer.Nfc(subject));
}
