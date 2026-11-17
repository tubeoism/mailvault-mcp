using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace PstDistill.Core.Text;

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
}
