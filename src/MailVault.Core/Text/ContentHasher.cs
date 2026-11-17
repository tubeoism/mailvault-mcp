using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MailVault.Core.Text;

public static class ContentHasher
{
    /// <summary>
    /// SHA-256 over Sender | SentDate (UTC, second precision) | NormalizedSubject | CleanBody.
    /// Identical messages found in overlapping PST backups produce the same hash.
    /// </summary>
    public static string Compute(string? sender, DateTimeOffset? sent, string? subject, string? body)
    {
        var sb = new StringBuilder();
        sb.Append((sender ?? "").Trim().ToLowerInvariant()).Append('\u001f');
        sb.Append(sent is { } d
            ? d.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)
            : "nodate").Append('\u001f');
        sb.Append(SubjectNormalizer.Normalize(subject)).Append('\u001f');
        sb.Append(TextNormalizer.ForHash(body));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    /// <summary>Attachment lists ("a.pdf; b.xlsx") compared as sets of names, ignoring case and order.</summary>
    public static bool SameAttachments(string? a, string? b) => NormalizeAttachments(a) == NormalizeAttachments(b);

    /// <summary>Variant of a content hash for a message that differs from an earlier one only by its attachments.</summary>
    public static string WithAttachments(string hash, string? attachmentNames) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(hash + "\u001fatt:" + NormalizeAttachments(attachmentNames))));

    private static string NormalizeAttachments(string? names) =>
        string.Join("\u001f", (names ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(n => n.ToLowerInvariant()).Order(StringComparer.Ordinal));
}
