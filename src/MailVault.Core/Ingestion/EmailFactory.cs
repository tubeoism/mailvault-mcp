using MailVault.Core.Domain;
using MailVault.Core.Text;
using MailVault.Core.Threading;

namespace MailVault.Core.Ingestion;

public static class EmailFactory
{
    /// <summary>Maps a source message to a deduplicable <see cref="EmailRecord"/> (hash, normalised subject, delta body).</summary>
    public static EmailRecord Create(SourceMessage m)
    {
        var body = TextNormalizer.CleanBody(m.BodyText);
        var sender = m.SenderAddress ?? m.SenderName ?? "";
        var hash = ContentHasher.Compute(sender, m.SentDate, m.Subject, body);
        var strip = QuoteStripper.Strip(body);
        return new EmailRecord
        {
            ContentHash = hash,
            MessageId = NullIfEmpty(m.MessageId),
            InReplyTo = NullIfEmpty(m.InReplyTo),
            References = NullIfEmpty(m.References),
            ConversationTopic = NullIfEmpty(m.ConversationTopic),
            ConversationRoot = ThreadBuilder.ConversationRoot(m.ConversationIndex),
            SenderName = NullIfEmpty(m.SenderName),
            SenderAddress = NullIfEmpty(m.SenderAddress),
            ToList = string.Join("; ", m.To),
            CcList = string.Join("; ", m.Cc),
            BccList = string.Join("; ", m.Bcc),
            Subject = m.Subject ?? "",
            NormalizedSubject = SubjectNormalizer.Normalize(m.Subject),
            SentUtc = m.SentDate?.UtcDateTime,
            FolderPath = m.FolderPath,
            AttachmentNames = string.Join("; ", m.AttachmentNames),
            AttachmentCount = m.AttachmentNames.Count,
            BodyText = body,
            BodyDelta = strip.Delta,
            TextLen = strip.Delta.Length + (m.Subject ?? "").Length,
            EmlPath = EmlRelativePath(hash),
        };
    }

    public static string EmlRelativePath(string hash) => Path.Combine("store", hash[..2], hash + ".eml");

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
