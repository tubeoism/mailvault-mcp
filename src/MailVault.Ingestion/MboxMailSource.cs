using MimeKit;
using MailVault.Core.Domain;
using MailVault.Core.Ingestion;
using MailVault.Core.Text;

namespace MailVault.Ingestion;

/// <summary>Opens every mail archive format the app reads: Outlook .pst/.ost and Unix mbox (.mbox).</summary>
public sealed class MailSourceFactory : IMailSourceFactory
{
    private readonly IMailSourceFactory[] _all = [new PstMailSourceFactory(), new MboxMailSourceFactory()];

    public bool CanOpen(string path) => _all.Any(f => f.CanOpen(path));

    public IMailSource Open(string path) =>
        (_all.FirstOrDefault(f => f.CanOpen(path)) ?? throw new NotSupportedException($"Unsupported mail archive: {path}")).Open(path);
}

public sealed class MboxMailSourceFactory : IMailSourceFactory
{
    public bool CanOpen(string path) => path.EndsWith(".mbox", StringComparison.OrdinalIgnoreCase);

    public IMailSource Open(string path) => new MboxMailSource(path);
}

/// <summary>
/// Read-only reader of a Unix mbox file (Gmail Takeout, Thunderbird, Apple Mail export) with MimeKit. The whole file is one
/// folder named after it; an item's key is the byte offset of its "From " line, which stays stable while the file is
/// only appended to. The file is opened with FileAccess.Read and never written.
/// </summary>
public sealed class MboxMailSource : IMailSource
{
    public string Path { get; }

    public MboxMailSource(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("mbox file not found", path);
        Path = path;
        TextNormalizer.EnsureCodePages();
    }

    private FileStream OpenRead() =>
        new(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);

    public IReadOnlyList<SourceFolder> GetFolders()
    {
        using var s = OpenRead();
        var count = CountMessages(s);
        return count == 0 ? [] : [new SourceFolder(System.IO.Path.GetFileNameWithoutExtension(Path), count, Path)];
    }

    /// <summary>Lines starting with "From " (the mbox separator; body lines are escaped as "&gt;From ").</summary>
    internal static int CountMessages(Stream s)
    {
        var buf = new byte[1 << 16];
        var count = 0;
        var atLineStart = true;
        var match = 0;                       // bytes of "From " matched at the start of the current line
        ReadOnlySpan<byte> marker = "From "u8;
        int n;
        while ((n = s.Read(buf, 0, buf.Length)) > 0)
        {
            for (var i = 0; i < n; i++)
            {
                var b = buf[i];
                if (b == (byte)'\n') { atLineStart = true; match = 0; continue; }
                if (!atLineStart) continue;
                if (b == marker[match])
                {
                    if (++match == marker.Length) { count++; atLineStart = false; match = 0; }
                }
                else { atLineStart = false; match = 0; }
            }
        }
        return count;
    }

    public IEnumerable<SourceReadResult> ReadFolder(SourceFolder folder, IReadOnlySet<string> skipKeys, CancellationToken ct)
    {
        using var stream = OpenRead();
        var parser = new MimeParser(stream, MimeFormat.Mbox);
        while (!parser.IsEndOfStream)
        {
            ct.ThrowIfCancellationRequested();
            MimeMessage? msg = null;
            string? error = null;
            try { msg = parser.ParseMessage(ct); }
            catch (FormatException ex) { error = ex.Message; }
            var key = "mbox:" + parser.MboxMarkerOffset.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (msg is null)
            {
                // The rest of the file cannot be split reliably: report it once; the folder stays open until fixed.
                yield return new SourceReadResult(null, false, $"mbox '{folder.Path}' at byte {parser.MboxMarkerOffset}: {error}", key);
                yield break;
            }
            if (skipKeys.Contains(key)) continue;
            SourceReadResult result;
            try
            {
                var sm = Map(msg, folder.Path, key);
                var captured = msg;
                result = new SourceReadResult(new SourceEnvelope(sm, s => captured.WriteTo(FormatOptions.Default, s),
                    Math.Max(0, parser.Position - parser.MboxMarkerOffset)), false, null, key);
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException)
            {
                result = new SourceReadResult(null, false, $"Message at byte {parser.MboxMarkerOffset} in '{folder.Path}': {ex.Message}", key);
            }
            yield return result;
        }
    }

    internal static SourceMessage Map(MimeMessage m, string folderPath, string key)
    {
        var from = m.From.Mailboxes.FirstOrDefault() ?? m.Sender;
        var html = m.HtmlBody;
        var body = m.TextBody;
        if (string.IsNullOrWhiteSpace(body) && html is not null) body = HtmlText.ToText(html);
        static List<MailAddressInfo> List(InternetAddressList l) =>
            l.Mailboxes.Select(x => new MailAddressInfo(TextNormalizer.Nfc(x.Name), x.Address?.ToLowerInvariant())).ToList();
        var headers = string.Join("\r\n", m.Headers.Select(h => h.ToString()));
        return new SourceMessage
        {
            SourceKey = key,
            FolderPath = folderPath,
            MessageClass = "IPM.Note",
            MessageId = string.IsNullOrWhiteSpace(m.MessageId) ? null : "<" + m.MessageId.Trim('<', '>') + ">",
            InReplyTo = string.IsNullOrWhiteSpace(m.InReplyTo) ? null : "<" + m.InReplyTo.Trim('<', '>') + ">",
            References = m.References.Count == 0 ? null : string.Join(" ", m.References.Select(r => "<" + r + ">")),
            ConversationTopic = TextNormalizer.Nfc(m.Headers["Thread-Topic"]),
            ConversationIndex = TryBase64(m.Headers["Thread-Index"]),
            SenderName = TextNormalizer.Nfc(from?.Name),
            SenderAddress = from?.Address?.ToLowerInvariant(),
            To = List(m.To),
            Cc = List(m.Cc),
            Bcc = List(m.Bcc),
            Subject = TextNormalizer.Nfc(m.Subject),
            SentDate = m.Date == DateTimeOffset.MinValue ? null : m.Date,
            BodyText = TextNormalizer.Nfc(TextNormalizer.DecodeStrayEntities(body)),
            BodyHtml = html,
            AttachmentNames = m.Attachments.Select(a => TextNormalizer.Nfc(a switch
            {
                MessagePart mp => (mp.Message?.Subject ?? "message") + ".eml",
                MimePart p => p.FileName ?? "attachment",
                _ => "attachment",
            })).ToList(),
            TransportHeaders = headers,
        };
    }

    private static byte[]? TryBase64(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        try { return Convert.FromBase64String(s.Trim()); }
        catch (FormatException) { return null; }
    }

    public void Dispose() { }
}
