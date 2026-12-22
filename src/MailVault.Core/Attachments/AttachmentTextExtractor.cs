using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using W = DocumentFormat.OpenXml.Wordprocessing;
using S = DocumentFormat.OpenXml.Spreadsheet;
using D = DocumentFormat.OpenXml.Drawing;

namespace MailVault.Core.Attachments;

/// <param name="Status">ok, empty (no text: e.g. a scanned PDF), unsupported (no extractor: images, old .doc/.xls…), too_large or failed.</param>
public sealed record ExtractedText(string Status, string Text, string? Error = null)
{
    public static ExtractedText Of(string text)
    {
        var t = AttachmentTextExtractor.Normalize(text);
        return t.Length == 0 ? new ExtractedText("empty", "") : new ExtractedText("ok", t);
    }
}

/// <summary>
/// Plain text of an attachment for search and for the AI: PDF (text layer only — no OCR), Word, Excel, PowerPoint
/// (Office Open XML), plain text/CSV/XML/JSON, HTML and attached emails. Works on bytes in memory; never writes files.
/// </summary>
public static partial class AttachmentTextExtractor
{
    /// <summary>Bump when extraction changes meaningfully: attachments are then extracted again.</summary>
    public const string Version = "1";
    public const int MaxChars = 200_000;

    /// <summary>
    /// Caps the XML read from any single part of a Word/Excel/PowerPoint file (a small zip can inflate to gigabytes of XML):
    /// a part beyond it fails the extraction (status failed) instead of exhausting memory.
    /// </summary>
    private static readonly DocumentFormat.OpenXml.Packaging.OpenSettings OfficeLimits = new() { MaxCharactersInPart = 64L * 1024 * 1024 };
    public const int MaxPdfPages = 300;
    public const int MaxCells = 50_000;

    public static IReadOnlyList<string> Supported { get; } =
        [".pdf", ".docx", ".docm", ".xlsx", ".xlsm", ".pptx", ".txt", ".csv", ".md", ".log", ".json", ".xml", ".htm", ".html", ".eml"];

    public static bool IsSupported(string fileName) => Supported.Contains(Path.GetExtension(fileName ?? "").ToLowerInvariant());

    public static ExtractedText Extract(string fileName, byte[] data) => Extract(fileName, data.AsMemory());

    public static ExtractedText Extract(string fileName, ReadOnlyMemory<byte> data)
    {
        var ext = Path.GetExtension(fileName ?? "").ToLowerInvariant();
        try
        {
            return ext switch
            {
                ".pdf" => Pdf(data),
                ".docx" or ".docm" => Docx(data),
                ".xlsx" or ".xlsm" => Xlsx(data),
                ".pptx" => Pptx(data),
                ".txt" or ".csv" or ".md" or ".log" or ".json" or ".xml" => ExtractedText.Of(Decode(data.Span)),
                ".htm" or ".html" => ExtractedText.Of(HtmlToText(Decode(data.Span))),
                ".eml" => Eml(data),
                _ => new ExtractedText("unsupported", ""),
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new ExtractedText("failed", "", Shorten(ex.GetType().Name + ": " + ex.Message));
        }
    }

    /// <summary>A read-only stream over the same bytes, without copying them.</summary>
    private static MemoryStream Stream(ReadOnlyMemory<byte> data) =>
        System.Runtime.InteropServices.MemoryMarshal.TryGetArray(data, out var a) && a.Array is not null
            ? new MemoryStream(a.Array, a.Offset, a.Count, writable: false) : new MemoryStream(data.ToArray(), writable: false);

    private static ExtractedText Pdf(ReadOnlyMemory<byte> data)
    {
        using var doc = PdfDocument.Open(data);
        var sb = new StringBuilder();
        foreach (var page in doc.GetPages())
        {
            if (page.Number > MaxPdfPages || sb.Length > MaxChars) break;
            string text;
            try { text = ContentOrderTextExtractor.GetText(page); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { text = page.Text; }
            sb.AppendLine(text);
        }
        return ExtractedText.Of(sb.ToString());
    }

    private static ExtractedText Docx(ReadOnlyMemory<byte> data)
    {
        using var ms = Stream(data);
        using var doc = WordprocessingDocument.Open(ms, false, OfficeLimits);
        var sb = new StringBuilder();
        var body = doc.MainDocumentPart?.Document?.Body;
        if (body is not null)
            foreach (var p in body.Descendants<W.Paragraph>())
            {
                sb.AppendLine(p.InnerText);
                if (sb.Length > MaxChars) break;
            }
        return ExtractedText.Of(sb.ToString());
    }

    private static ExtractedText Xlsx(ReadOnlyMemory<byte> data)
    {
        using var ms = Stream(data);
        using var doc = SpreadsheetDocument.Open(ms, false, OfficeLimits);
        var wb = doc.WorkbookPart;
        if (wb?.Workbook?.Sheets is null) return new ExtractedText("empty", "");
        var shared = wb.SharedStringTablePart?.SharedStringTable?.Elements<S.SharedStringItem>().Select(i => i.InnerText).ToList() ?? [];
        var sb = new StringBuilder();
        var cells = 0;
        foreach (var sheet in wb.Workbook.Sheets.Elements<S.Sheet>())
        {
            if (sheet.Id?.Value is not { } rid || wb.GetPartById(rid) is not WorksheetPart part) continue;
            sb.Append("## ").AppendLine(sheet.Name?.Value);
            foreach (var row in part.Worksheet?.Descendants<S.Row>() ?? [])
            {
                var values = new List<string>();
                foreach (var c in row.Elements<S.Cell>())
                {
                    var v = c.CellValue?.Text ?? c.InlineString?.InnerText ?? "";
                    if (c.DataType?.Value == S.CellValues.SharedString && int.TryParse(v, out var i) && i >= 0 && i < shared.Count) v = shared[i];
                    if (v.Length > 0) values.Add(v);
                    if (++cells > MaxCells) break;
                }
                if (values.Count > 0) sb.AppendLine(string.Join('\t', values));
                if (cells > MaxCells || sb.Length > MaxChars) break;
            }
            if (cells > MaxCells || sb.Length > MaxChars) break;
        }
        return ExtractedText.Of(sb.ToString());
    }

    private static ExtractedText Pptx(ReadOnlyMemory<byte> data)
    {
        using var ms = Stream(data);
        using var doc = PresentationDocument.Open(ms, false, OfficeLimits);
        var sb = new StringBuilder();
        var n = 0;
        foreach (var slide in doc.PresentationPart?.SlideParts ?? [])
        {
            sb.Append("## Slide ").AppendLine((++n).ToString(System.Globalization.CultureInfo.InvariantCulture));
            foreach (var p in slide.Slide?.Descendants<D.Paragraph>() ?? []) sb.AppendLine(p.InnerText);
            if (sb.Length > MaxChars) break;
        }
        return ExtractedText.Of(sb.ToString());
    }

    private static ExtractedText Eml(ReadOnlyMemory<byte> data)
    {
        using var ms = Stream(data);
        var m = MimeKit.MimeMessage.Load(ms);
        return ExtractedText.Of($"{m.Subject}\n{m.From}\n{m.Date:yyyy-MM-dd}\n\n" + (m.TextBody ?? HtmlToText(m.HtmlBody ?? "")));
    }

    /// <summary>UTF-8 (with or without BOM) or UTF-16 with BOM; otherwise Windows-1252/Latin-1.</summary>
    internal static string Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 2 && (data[0] == 0xFF && data[1] == 0xFE || data[0] == 0xFE && data[1] == 0xFF))
            return (data[0] == 0xFF ? Encoding.Unicode : Encoding.BigEndianUnicode).GetString(data[2..]);
        try { return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(data).TrimStart('﻿'); }
        catch (DecoderFallbackException) { return Encoding.Latin1.GetString(data); }
    }

    internal static string HtmlToText(string html)
    {
        var s = ScriptStyle().Replace(html, " ");
        s = BlockTag().Replace(s, "\n");
        s = Tag().Replace(s, " ");
        return WebUtility.HtmlDecode(s);
    }

    internal static string Normalize(string text)
    {
        var t = (text ?? "").Replace('\0', ' ').Replace("\r\n", "\n").Replace('\r', '\n');
        t = Spaces().Replace(t, " ").Replace(" \n", "\n").Replace("\n ", "\n");
        t = BlankLines().Replace(t, "\n\n").Trim();
        return t.Length > MaxChars ? t[..MaxChars] : t;
    }

    private static string Shorten(string s) => s.Length > 300 ? s[..300] : s;

    [GeneratedRegex(@"<(script|style)[^>]*>.*?</\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ScriptStyle();
    [GeneratedRegex(@"<(br|/p|/div|/tr|/li|/h\d)[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockTag();
    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex Tag();
    [GeneratedRegex(@"[ \t\f\v ]+")]
    private static partial Regex Spaces();
    [GeneratedRegex(@"\n\s*\n(\s*\n)+")]
    private static partial Regex BlankLines();
}
