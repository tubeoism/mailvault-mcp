using System.Text.RegularExpressions;

namespace PstDistill.Core.Text;

public sealed record StripResult(string Delta, string QuotedTail, bool HadQuote, bool HadSignature);

/// <summary>
/// Removes nested reply quotes (Gmail/Apple "On … wrote:", Vietnamese "Vào … đã viết:", Outlook header blocks in
/// English/Vietnamese, "-----Original Message-----", "&gt;" lines) and trailing signatures/disclaimers so that each
/// message keeps only its own delta content. Pure and deterministic.
/// </summary>
public static partial class QuoteStripper
{
    // ---- single-line quote markers ----
    [GeneratedRegex(@"^(?:On|Le|Am|El)\s.{3,250}\s(?:wrote|a écrit|schrieb|escribió)\s*:\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex OnWrote();

    [GeneratedRegex(@"^Vào\s.{3,250}\s(?:đã\s+)?viết\s*:\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex VaoVietMarker();

    [GeneratedRegex(@"^-{2,}\s*(?:Original Message|Forwarded message|Thư gốc|Tin nhắn gốc|Thư chuyển tiếp|Reply message|Message d'origine)\s*-{2,}\s*$|^Begin forwarded message\s*:?\s*$|^-{5,}\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex OriginalMessage();

    [GeneratedRegex(@"^_{10,}\s*$")]
    private static partial Regex Underscores();

    // ---- Outlook header block (EN/VI/FR/DE) ----
    [GeneratedRegex(@"^\*?(?:From|Từ|Tu|De|Von|Người gửi)\s*\*?\s*:\s*\S", RegexOptions.IgnoreCase)]
    private static partial Regex HeaderFrom();

    [GeneratedRegex(@"^\*?(?:Sent|Date|Đã gửi|Da gui|Ngày gửi|Ngày|Gửi|Envoyé|Gesendet)\s*\*?\s*:", RegexOptions.IgnoreCase)]
    private static partial Regex HeaderSent();

    [GeneratedRegex(@"^\*?(?:To|Subject|Cc|Đến|Den|Tới|Chủ đề|Chu de|Tiêu đề|Objet|Betreff|An|À)\s*\*?\s*:", RegexOptions.IgnoreCase)]
    private static partial Regex HeaderOther();

    // ---- signatures / disclaimers ----
    [GeneratedRegex(@"^(?:--|—|-- )\s*$")]
    private static partial Regex SigDashes();

    [GeneratedRegex(@"^(?:best|kind|warm|warmest|many thanks (?:and|&)|thanks (?:and|&)|thank you (?:and|&))?\s*(?:regards|rgds|wishes)[,.!]?\s*$|^(?:sincerely|cheers|br|brgds|thanks|thank you|many thanks|trân trọng|tran trong|thân ái|than ai|thân mến|than men|chân thành cảm ơn|cảm ơn|cám ơn|xin cảm ơn)[,.!]*\s*$|^yours (?:sincerely|faithfully|truly)[,.]?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex SignOff();

    [GeneratedRegex(@"^(?:Sent from my|Sent from Mail for|Get Outlook for|Gửi từ|Được gửi từ)\b", RegexOptions.IgnoreCase)]
    private static partial Regex MobileFooter();

    [GeneratedRegex(@"^(?:\W*)(?:confidentiality|disclaimer|this (?:e-?mail|message) (?:and any|is|may) |the information (?:contained|in this)|thông tin trong (?:email|thư)|lưu ý bảo mật|please consider the environment)", RegexOptions.IgnoreCase)]
    private static partial Regex Disclaimer();

    private const int MaxSignatureLines = 14;

    public static StripResult Strip(string? body)
    {
        var text = TextNormalizer.CleanBody(body);
        if (text.Length == 0) return new StripResult("", "", false, false);

        var lines = text.Split('\n');
        var cut = FindQuoteStart(lines);
        var hadQuote = cut < lines.Length;
        var own = lines.Take(cut).Where(l => !l.StartsWith('>')).ToList();
        if (own.Count != cut) hadQuote = true;
        var tail = hadQuote ? string.Join('\n', lines.Skip(cut)).Trim() : "";

        var (withoutSig, hadSig) = StripSignature(own);
        var delta = string.Join('\n', withoutSig).Trim();
        return new StripResult(delta, tail, hadQuote, hadSig);
    }

    internal static int FindQuoteStart(string[] lines)
    {
        for (int i = 0; i < lines.Length; i++)
        {
            var l = lines[i];
            if (l.Length == 0) continue;

            if (OriginalMessage().IsMatch(l))
            {
                // A bare "-----" separator only counts when an Outlook header block follows.
                if (!l.All(c => c == '-') || LooksLikeHeaderBlock(lines, i + 1)) return i;
            }
            if (OnWrote().IsMatch(l) || VaoVietMarker().IsMatch(l)) return i;

            // "On Mon, 1 Jan 2024 at 10:00, Name <x@y>" + "wrote:" on the next line (wrapped).
            if (i + 1 < lines.Length && l.Length < 250)
            {
                var joined = l + " " + lines[i + 1];
                if ((l.StartsWith("On ", StringComparison.OrdinalIgnoreCase) && OnWrote().IsMatch(joined)) ||
                    (l.StartsWith("Vào ", StringComparison.OrdinalIgnoreCase) && VaoVietMarker().IsMatch(joined)))
                    return i;
            }

            if (Underscores().IsMatch(l) && LooksLikeHeaderBlock(lines, i + 1)) return i;
            if (HeaderFrom().IsMatch(l) && LooksLikeHeaderBlock(lines, i)) return i;
        }
        return lines.Length;
    }

    /// <summary>An Outlook-style quoted header: From: followed within 5 lines by Sent/Date and To/Subject.</summary>
    private static bool LooksLikeHeaderBlock(string[] lines, int start)
    {
        // skip blank lines
        while (start < lines.Length && lines[start].Length == 0) start++;
        if (start >= lines.Length || !HeaderFrom().IsMatch(lines[start])) return false;
        bool sent = false, other = false;
        for (int j = start + 1; j < Math.Min(lines.Length, start + 7); j++)
        {
            if (HeaderSent().IsMatch(lines[j])) sent = true;
            else if (HeaderOther().IsMatch(lines[j])) other = true;
        }
        return sent && other;
    }

    private static (List<string> Lines, bool HadSignature) StripSignature(List<string> lines)
    {
        // trim trailing blanks
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        if (lines.Count == 0) return (lines, false);

        int cutAt = -1;
        int scanFrom = Math.Max(0, lines.Count - MaxSignatureLines - 1);

        for (int i = lines.Count - 1; i >= scanFrom; i--)
        {
            var l = lines[i];
            if (SigDashes().IsMatch(l) || MobileFooter().IsMatch(l)) cutAt = i;
            else if (SignOff().IsMatch(l) && i > 0) cutAt = i;          // keep a bare "Thanks" if it is the only content
        }
        // Disclaimers can be long; scan the whole body for the first one after some content.
        for (int i = 1; i < lines.Count; i++)
        {
            if (Disclaimer().IsMatch(lines[i]) && (cutAt < 0 || i < cutAt)) { cutAt = i; break; }
        }

        if (cutAt <= 0) return (lines, false);
        var kept = lines.Take(cutAt).ToList();
        while (kept.Count > 0 && kept[^1].Length == 0) kept.RemoveAt(kept.Count - 1);
        return (kept, true);
    }
}
