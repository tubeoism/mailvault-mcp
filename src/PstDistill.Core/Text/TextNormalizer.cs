using System.Text;
using System.Text.RegularExpressions;

namespace PstDistill.Core.Text;

public static partial class TextNormalizer
{
    private static int _registered;

    /// <summary>Registers legacy code pages (Windows-1258 Vietnamese, etc.). Idempotent.</summary>
    public static void EnsureCodePages()
    {
        if (Interlocked.Exchange(ref _registered, 1) == 0)
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    /// <summary>NFC normalisation (Windows-1258 text uses combining tone marks) and control-char cleanup.</summary>
    public static string Nfc(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var cleaned = s.Replace("\0", "");
        return cleaned.IsNormalized(NormalizationForm.FormC) ? cleaned : cleaned.Normalize(NormalizationForm.FormC);
    }

    [GeneratedRegex(@"[ \t ​‌‍﻿]+")]
    private static partial Regex InlineSpace();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex ManyNewlines();

    /// <summary>Normalises line endings and collapses whitespace while keeping paragraph breaks.</summary>
    public static string CleanBody(string? s)
    {
        var t = Nfc(s).Replace("\r\n", "\n").Replace('\r', '\n');
        t = InlineSpace().Replace(t, " ");
        var lines = t.Split('\n').Select(l => l.Trim());
        t = string.Join('\n', lines);
        t = ManyNewlines().Replace(t, "\n\n");
        return t.Trim();
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex AnyWhitespace();

    /// <summary>Whitespace-insensitive form used for hashing.</summary>
    public static string ForHash(string? s) => AnyWhitespace().Replace(Nfc(s), " ").Trim().ToLowerInvariant();

    /// <summary>Decodes bytes using a Windows code page / charset, falling back to UTF-8.</summary>
    public static string Decode(byte[] bytes, int? codePage = null, string? charset = null)
    {
        EnsureCodePages();
        Encoding? enc = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(charset)) enc = Encoding.GetEncoding(charset.Trim().Trim('"'));
            else if (codePage is > 0) enc = Encoding.GetEncoding(codePage.Value);
        }
        catch (ArgumentException) { }
        catch (NotSupportedException) { }
        enc ??= Encoding.UTF8;
        return Nfc(enc.GetString(bytes));
    }

    [GeneratedRegex(@"&(?:#\d{2,6}|#x[0-9a-fA-F]{2,5}|[a-zA-Z]{2,8});")]
    private static partial Regex HtmlEntity();

    /// <summary>Decodes HTML entities that some mailers leave inside plain-text bodies (e.g. "K&amp;iacute;nh g&amp;#7917;i").</summary>
    public static string DecodeStrayEntities(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return HtmlEntity().Matches(s).Count >= 3 ? System.Net.WebUtility.HtmlDecode(s) : s;
    }

    public static string Truncate(string? s, int max) =>
        string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s[..max] + "…";
}
