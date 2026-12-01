using MimeKit;
using MailVault.Core.Domain;
using MailVault.Core.Ingestion;
using MailVault.Core.Text;
using XstReader;

namespace MailVault.Ingestion;

public sealed class PstMailSourceFactory : IMailSourceFactory
{
    public bool CanOpen(string path) =>
        path.EndsWith(".pst", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".ost", StringComparison.OrdinalIgnoreCase);

    public IMailSource Open(string path) => new PstMailSource(path);
}

/// <summary>
/// Read-only adapter over the vendored XstReader (Ms-PL) pure C# [MS-PST] parser.
/// The file is only ever opened with FileAccess.Read / FileShare.Read.
/// </summary>
public sealed class PstMailSource : IMailSource
{
    private const ushort TagMessageClass = 0x001A;
    private const ushort TagConversationTopic = 0x0070;
    private const ushort TagConversationIndex = 0x0071;
    private const ushort TagTransportHeaders = 0x007D;
    private const ushort TagInternetMessageId = 0x1035;
    private const ushort TagInternetReferences = 0x1039;
    private const ushort TagInReplyTo = 0x1042;
    private const ushort TagInternetCodepage = 0x3FDE;
    private const ushort TagSenderEmail = 0x0C1F;
    private const ushort TagSenderName = 0x0C1A;
    private const ushort TagSenderSmtp = 0x5D01;
    private const ushort TagSentReprSmtp = 0x5D02;
    private const ushort TagSentReprEmail = 0x0065;
    private const ushort TagSmtpAddress = 0x39FE;
    private const ushort TagDisplayName = 0x3001;

    private readonly XstFile _xst;
    private Folder? _root;

    public string Path { get; }

    public PstMailSource(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("PST file not found", path);
        Path = path;
        TextNormalizer.EnsureCodePages();
        _xst = new XstFile(path);
    }

    public IReadOnlyList<SourceFolder> GetFolders()
    {
        _root ??= _xst.ReadFolderTree();
        var list = new List<SourceFolder>();
        void Walk(Folder f, string parent)
        {
            var path = string.IsNullOrEmpty(parent) ? (f.Name ?? "") : parent + "\\" + f.Name;
            if (f.ContentCount > 0) list.Add(new SourceFolder(path, (int)f.ContentCount, f));
            foreach (var sub in f.Folders) Walk(sub, path);
        }
        Walk(_root, "");
        return list;
    }

    public IEnumerable<SourceReadResult> ReadFolder(SourceFolder folder, IReadOnlySet<string> skipKeys, CancellationToken ct)
    {
        var f = (Folder)folder.Handle;
        List<Message>? messages = null;
        string? folderError = null;
        try { messages = _xst.ReadMessages(f); }
        catch (Exception ex) { folderError = $"Folder '{folder.Path}': {ex.Message}"; }
        if (messages is null)
        {
            yield return new SourceReadResult(null, false, folderError, "folder:" + folder.Path, FolderError: true);
            yield break;
        }

        // Memory: the folder object and our list would otherwise keep every message (bodies, properties) of a
        // 10k-item folder alive until the folder is finished. Drop each reference as soon as it has been handed out.
        f.Messages.Clear();
        try
        {
            for (int i = 0; i < messages.Count; i++)
            {
                var m = messages[i];
                messages[i] = null!;
                ct.ThrowIfCancellationRequested();
                var key = m.NodeId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (skipKeys.Contains(key)) continue;

                var cls = m.MessageClass;
                if (cls is not null && !cls.StartsWith("IPM.Note", StringComparison.OrdinalIgnoreCase))
                {
                    yield return new SourceReadResult(null, true, null, key, cls);
                    continue;
                }

                SourceReadResult result;
                try
                {
                    _xst.ReadMessageDetails(m);
                    cls ??= GetString(m, TagMessageClass);
                    if (cls is not null && !cls.StartsWith("IPM.Note", StringComparison.OrdinalIgnoreCase))
                        result = new SourceReadResult(null, true, null, key, cls);
                    else
                    {
                        var sm = Map(m, folder.Path, key);
                        ReleaseMappedContent(m);
                        var captured = m;
                        result = new SourceReadResult(new SourceEnvelope(sm, s =>
                        {
                            try { WriteEml(captured, sm, s); }
                            finally { captured.SaveAttachments([]); }
                        }), false, null, key);
                    }
                }
                catch (Exception ex)
                {
                    result = new SourceReadResult(null, false, $"Message {key} in '{folder.Path}': {ex.Message}", key);
                }
                yield return result;
            }
        }
        finally
        {
            f.Messages.Clear(); // release memory of large folders
        }
    }

    // ------------------------------------------------------------------ mapping
    private static Property? Prop(Message m, ushort tag) => m.Properties.FirstOrDefault(p => (ushort)p.Tag == tag);

    private static string? GetString(Message m, ushort tag) => Prop(m, tag)?.Value as string;

    private static string? GetString(Recipient r, ushort tag) =>
        r.Properties.FirstOrDefault(p => (ushort)p.Tag == tag)?.Value as string;

    // Exchange legacy DN ("/O=EXCHANGELABS/OU=…/CN=…") → SMTP, learned from recipient tables. Sent items written by
    // the mailbox owner only carry the DN for the sender, while mail addressed to the owner carries both forms.
    private readonly Dictionary<string, string> _dnToSmtp = new(StringComparer.OrdinalIgnoreCase);

    private static bool IsExchangeDn(string? s) => s is not null && s.StartsWith("/O=", StringComparison.OrdinalIgnoreCase);

    internal SourceMessage Map(Message m, string folderPath, string key)
    {
        var headersRaw = GetString(m, TagTransportHeaders);
        HeaderList? headers = null;
        if (!string.IsNullOrWhiteSpace(headersRaw))
        {
            try { headers = HeaderList.Load(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(headersRaw + "\r\n\r\n"))); }
            catch (FormatException) { }
        }

        string? msgId = GetString(m, TagInternetMessageId) ?? headers?[HeaderId.MessageId];
        string? inReplyTo = GetString(m, TagInReplyTo) ?? headers?[HeaderId.InReplyTo];
        string? references = GetString(m, TagInternetReferences) ?? headers?[HeaderId.References];

        var senderAddress = FirstSmtp(GetString(m, TagSenderSmtp), GetString(m, TagSentReprSmtp),
                                      GetString(m, TagSenderEmail), GetString(m, TagSentReprEmail));
        if (senderAddress is null && headers?[HeaderId.From] is { } fromHeader &&
            InternetAddressList.TryParse(fromHeader, out var fl) && fl.Mailboxes.FirstOrDefault() is { } mb)
            senderAddress = mb.Address;
        var senderName = m.From ?? GetString(m, TagSenderName);

        foreach (var r in m.Recipients)
        {
            var smtp = FirstSmtp(GetString(r, TagSmtpAddress), r.EmailAddress);
            if (smtp is not null && IsExchangeDn(r.EmailAddress)) _dnToSmtp.TryAdd(r.EmailAddress, smtp.ToLowerInvariant());
        }
        if (senderAddress is null)
        {
            foreach (var dn in new[] { GetString(m, TagSenderEmail), GetString(m, TagSentReprEmail) })
                if (IsExchangeDn(dn) && _dnToSmtp.TryGetValue(dn!, out var smtp)) { senderAddress = smtp; break; }
        }

        List<MailAddressInfo> Recips(RecipientType t) => m.Recipients
            .Where(r => r.RecipientType == t)
            .Select(r => new MailAddressInfo(
                TextNormalizer.Nfc(r.DisplayName ?? GetString(r, TagDisplayName)),
                (FirstSmtp(GetString(r, TagSmtpAddress), r.EmailAddress)
                 ?? (IsExchangeDn(r.EmailAddress) && _dnToSmtp.TryGetValue(r.EmailAddress, out var dnSmtp) ? dnSmtp : null))?.ToLowerInvariant()))
            .ToList();

        var html = GetHtml(m);
        var body = m.Body;
        if (string.IsNullOrWhiteSpace(body) && html is not null) body = HtmlText.ToText(html);
        if (string.IsNullOrWhiteSpace(body) && m.RtfCompressed is { Length: > 0 }) body = RtfToText(m.RtfCompressed);

        DateTimeOffset? sent = (m.Submitted ?? m.Received) is { } d ? new DateTimeOffset(DateTime.SpecifyKind(d, DateTimeKind.Utc)) : null;

        return new SourceMessage
        {
            SourceKey = key,
            FolderPath = folderPath,
            MessageClass = m.MessageClass,
            MessageId = msgId?.Trim(),
            InReplyTo = inReplyTo?.Trim(),
            References = references?.Trim(),
            ConversationTopic = TextNormalizer.Nfc(GetString(m, TagConversationTopic)),
            ConversationIndex = Prop(m, TagConversationIndex)?.Value as byte[],
            SenderName = TextNormalizer.Nfc(senderName),
            SenderAddress = senderAddress?.ToLowerInvariant(),
            To = Recips(RecipientType.To),
            Cc = Recips(RecipientType.Cc),
            Bcc = Recips(RecipientType.Bcc),
            Subject = TextNormalizer.Nfc(m.Subject),
            SentDate = sent,
            BodyText = TextNormalizer.Nfc(TextNormalizer.DecodeStrayEntities(body)),
            BodyHtml = html,
            AttachmentNames = m.Attachments.Where(a => (a.IsFile || a.IsEmail) && !a.Hide)
                                           .Select(a => TextNormalizer.Nfc(a.IsEmail ? (a.DisplayName ?? "message") + ".eml" : a.FileName ?? a.DisplayName ?? "attachment"))
                                           .ToList(),
            TransportHeaders = headersRaw,
        };
    }

    private static string? FirstSmtp(params string?[] candidates) =>
        candidates.FirstOrDefault(c => AddressParser.IsSmtp(c) && !c!.StartsWith("/O=", StringComparison.OrdinalIgnoreCase))?.Trim();

    private static string? GetHtml(Message m)
    {
        if (!string.IsNullOrEmpty(m.BodyHtml)) return m.BodyHtml;
        if (m.Html is { Length: > 0 } bytes)
        {
            int? cp = Prop(m, TagInternetCodepage)?.Value is int i ? i : null;
            string? charset = null;
            var probe = System.Text.Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 2048));
            var idx = probe.IndexOf("charset=", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                var rest = probe[(idx + 8)..].TrimStart('"', '\'');
                var end = rest.IndexOfAny(['"', '\'', ';', ' ', '>', '/']);
                charset = end > 0 ? rest[..end] : null;
            }
            return TextNormalizer.Decode(bytes, cp, charset);
        }
        return null;
    }

    internal static string RtfToText(byte[] compressed)
    {
        try
        {
            using var ms = new RtfDecompressor().Decompress(compressed, false);
            var rtf = System.Text.Encoding.Latin1.GetString(ms.ToArray());
            return RtfText.ToText(rtf);
        }
        catch (Exception) { return ""; }
    }

    // ------------------------------------------------------------------ .eml
    /// <summary>
    /// Everything needed later is now in the <see cref="SourceMessage"/>; only the attachment table (read lazily from the
    /// PST when the .eml is written) must stay on the XstReader message.
    /// </summary>
    internal static void ReleaseMappedContent(Message m)
    {
        m.Body = null;
        m.BodyHtml = null;
        m.Html = null;
        m.RtfCompressed = null;
        m.Properties.Clear();
        m.Recipients.Clear();
    }

    private void WriteEml(Message m, SourceMessage sm, Stream output)
    {
        var mime = BuildMime(m, sm, depth: 0);
        mime.WriteTo(FormatOptions.Default, output);
    }

    private MimeMessage BuildMime(Message m, SourceMessage sm, int depth)
    {
        var msg = new MimeMessage();
        msg.From.Add(MakeMailbox(sm.SenderName, sm.SenderAddress));
        foreach (var r in sm.To) msg.To.Add(MakeMailbox(r.Name, r.Address));
        foreach (var r in sm.Cc) msg.Cc.Add(MakeMailbox(r.Name, r.Address));
        foreach (var r in sm.Bcc) msg.Bcc.Add(MakeMailbox(r.Name, r.Address));
        msg.Subject = sm.Subject ?? "";
        if (sm.SentDate is { } d) msg.Date = d;
        if (!string.IsNullOrWhiteSpace(sm.MessageId))
        {
            try { msg.MessageId = sm.MessageId.Trim('<', '>', ' '); } catch (ArgumentException) { }
        }
        if (!string.IsNullOrWhiteSpace(sm.InReplyTo))
        {
            try { msg.InReplyTo = sm.InReplyTo.Trim('<', '>', ' '); } catch (ArgumentException) { }
        }
        if (!string.IsNullOrWhiteSpace(sm.References))
        {
            foreach (var id in Core.Threading.ThreadBuilder.ParseIds(sm.References))
            {
                try { msg.References.Add(id); } catch (ArgumentException) { }
            }
        }
        if (!string.IsNullOrEmpty(sm.ConversationTopic)) msg.Headers.Add("Thread-Topic", sm.ConversationTopic);
        if (sm.ConversationIndex is { Length: > 0 } ci) msg.Headers.Add("Thread-Index", Convert.ToBase64String(ci));
        msg.Headers.Add("X-MailVault-Folder", sm.FolderPath);

        var builder = new BodyBuilder { TextBody = sm.BodyText ?? "" };
        if (!string.IsNullOrEmpty(sm.BodyHtml)) builder.HtmlBody = sm.BodyHtml;

        foreach (var a in m.Attachments)
        {
            try
            {
                if (a.IsFile)
                {
                    // one copy only: BodyBuilder copies the stream into its own content, so no extra ToArray()
                    using var buf = new MemoryStream();
                    _xst.SaveAttachment(buf, a);
                    buf.Position = 0;
                    var name = TextNormalizer.Nfc(a.FileName ?? a.DisplayName ?? "attachment");
                    var contentType = ContentType.TryParse(a.MimeTag ?? "", out var ct) ? ct : null;
                    MimeEntity entity;
                    if (a.HasContentId && !string.IsNullOrEmpty(sm.BodyHtml) && a.Hide)
                    {
                        entity = contentType is null ? builder.LinkedResources.Add(name, buf)
                                                     : builder.LinkedResources.Add(name, buf, contentType);
                        entity.ContentId = a.ContentId;
                    }
                    else
                    {
                        entity = contentType is null ? builder.Attachments.Add(name, buf)
                                                     : builder.Attachments.Add(name, buf, contentType);
                    }
                }
                else if (a.IsEmail && depth < 3)
                {
                    var inner = _xst.OpenAttachedMessage(a);
                    var innerSm = Map(inner, sm.FolderPath, sm.SourceKey + "/" + depth);
                    var innerMime = BuildMime(inner, innerSm, depth + 1);
                    builder.Attachments.Add(new MessagePart { Message = innerMime });
                }
            }
            catch (Exception ex)
            {
                builder.Attachments.Add("MailVault-attachment-error.txt",
                    System.Text.Encoding.UTF8.GetBytes($"Attachment '{a.FileName}' could not be extracted: {ex.Message}"));
            }
        }
        msg.Body = builder.ToMessageBody();
        return msg;
    }

    private static MailboxAddress MakeMailbox(string? name, string? address)
    {
        var addr = AddressParser.IsSmtp(address) ? address! : "unknown@invalid";
        return new MailboxAddress(name ?? "", addr);
    }

    public void Dispose() { /* XstFile opens a short-lived read stream per call; nothing to release. */ }
}
