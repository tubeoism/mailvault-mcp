using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MigraDoc.DocumentObjectModel;
using MigraDoc.Rendering;
using MdTable = Markdig.Extensions.Tables.Table;
using MdTableRow = Markdig.Extensions.Tables.TableRow;
using MdTableCell = Markdig.Extensions.Tables.TableCell;
using MdParagraph = Markdig.Syntax.ParagraphBlock;

namespace MailVault.Core.Knowledge;

/// <summary>
/// Turns the Markdown of a profile (headings, paragraphs, bold/italic, lists, quotes, tables, code) into an A4 PDF with
/// PDFsharp/MigraDoc (MIT), entirely on the computer. Arial from the Windows fonts covers Vietnamese.
/// </summary>
public static class MarkdownPdf
{
    public const string Font = "Arial";
    private static readonly Lock FontLock = new();
    private static bool _fontsReady;

    public static MarkdownPipeline Pipeline { get; } = new MarkdownPipelineBuilder().UsePipeTables().UseEmphasisExtras().Build();

    private static void EnsureFonts()
    {
        lock (FontLock)
        {
            if (_fontsReady) return;
            // The core build of PDFsharp has no font resolver of its own; on Windows it may use the installed fonts.
            try { PdfSharp.Fonts.GlobalFontSettings.UseWindowsFontsUnderWindows = true; }
            catch (InvalidOperationException) { /* already configured by an earlier document */ }
            _fontsReady = true;
        }
    }

    public static void Write(string markdown, string path, string? title = null)
    {
        EnsureFonts();
        var doc = Build(markdown, title);
        var renderer = new PdfDocumentRenderer { Document = doc };
        renderer.RenderDocument();
        renderer.PdfDocument.Save(path);
    }

    internal static Document Build(string markdown, string? title)
    {
        var doc = new Document();
        if (title is not null) doc.Info.Title = title;
        var normal = doc.Styles[StyleNames.Normal]!;
        normal.Font.Name = Font;
        normal.Font.Size = 10.5;
        normal.ParagraphFormat.SpaceAfter = Unit.FromPoint(5);
        normal.ParagraphFormat.LineSpacingRule = LineSpacingRule.Multiple;
        normal.ParagraphFormat.LineSpacing = 1.15;
        Heading(doc, StyleNames.Heading1, 17, 0, 10);
        Heading(doc, StyleNames.Heading2, 13.5, 12, 5);
        Heading(doc, StyleNames.Heading3, 11.5, 9, 4);
        var quote = doc.Styles.AddStyle("Quote", StyleNames.Normal);
        quote.Font.Italic = true;
        quote.Font.Color = Colors.DimGray;
        quote.ParagraphFormat.LeftIndent = Unit.FromCentimeter(0.6);

        var section = doc.AddSection();
        section.PageSetup = doc.DefaultPageSetup.Clone();
        section.PageSetup.PageFormat = PageFormat.A4;
        section.PageSetup.LeftMargin = section.PageSetup.RightMargin = Unit.FromCentimeter(2.2);
        section.PageSetup.TopMargin = section.PageSetup.BottomMargin = Unit.FromCentimeter(2);
        var footer = section.Footers.Primary.AddParagraph();
        footer.Format.Alignment = ParagraphAlignment.Center;
        footer.Format.Font.Size = 8;
        footer.AddPageField();
        footer.AddText(" / ");
        footer.AddNumPagesField();

        foreach (var block in Markdown.Parse(markdown ?? "", Pipeline)) AddBlock(section, block, 0, null);
        return doc;
    }

    private static void Heading(Document doc, string name, double size, double before, double after)
    {
        var s = doc.Styles[name]!;
        s.Font.Name = Font;
        s.Font.Size = size;
        s.Font.Bold = true;
        s.Font.Color = Color.FromRgb(0x1F, 0x4E, 0x8C);
        s.ParagraphFormat.SpaceBefore = Unit.FromPoint(before);
        s.ParagraphFormat.SpaceAfter = Unit.FromPoint(after);
        s.ParagraphFormat.KeepWithNext = true;
    }

    private static void AddBlock(Section section, Block block, int level, string? style)
    {
        switch (block)
        {
            case HeadingBlock h:
                Inlines(section.AddParagraph(), h.Inline, h.Level switch { 1 => StyleNames.Heading1, 2 => StyleNames.Heading2, _ => StyleNames.Heading3 });
                break;
            case MdParagraph p:
            {
                var para = section.AddParagraph();
                if (style is not null) para.Style = style;
                if (level > 0) para.Format.LeftIndent = Unit.FromCentimeter(0.6 * level);
                Inlines(para, p.Inline, null);
                break;
            }
            case ListBlock list:
            {
                var n = int.TryParse(list.OrderedStart, out var start) ? start : 1;
                foreach (var item in list.OfType<ListItemBlock>())
                {
                    var marker = list.IsOrdered ? $"{n++}." : "•";
                    var first = true;
                    foreach (var child in item)
                    {
                        if (first && child is MdParagraph lp)
                        {
                            var para = section.AddParagraph();
                            para.Format.LeftIndent = Unit.FromCentimeter(0.6 * (level + 1));
                            para.Format.FirstLineIndent = Unit.FromCentimeter(-0.45);
                            para.Format.SpaceAfter = Unit.FromPoint(2);
                            para.AddText(marker + " ");
                            Inlines(para, lp.Inline, null);
                        }
                        else AddBlock(section, child, level + 1, style);
                        first = false;
                    }
                }
                break;
            }
            case QuoteBlock q:
                foreach (var child in q) AddBlock(section, child, level, "Quote");
                break;
            case FencedCodeBlock or CodeBlock:
            {
                var code = (LeafBlock)block;
                var para = section.AddParagraph(string.Join("\n", code.Lines.Lines.Take(code.Lines.Count).Select(l => l.ToString())));
                para.Format.Font.Name = "Courier New";
                para.Format.Font.Size = 9;
                para.Format.LeftIndent = Unit.FromCentimeter(0.5 + 0.6 * level);
                break;
            }
            case ThematicBreakBlock:
            {
                var para = section.AddParagraph();
                para.Format.Borders.Bottom.Width = 0.5;
                para.Format.Borders.Bottom.Color = Colors.LightGray;
                break;
            }
            case MdTable t:
                AddTable(section, t);
                break;
            case ContainerBlock c:
                foreach (var child in c) AddBlock(section, child, level, style);
                break;
        }
    }

    private static void AddTable(Section section, MdTable t)
    {
        var rows = t.OfType<MdTableRow>().ToList();
        var columns = rows.Count == 0 ? 0 : rows.Max(r => r.Count);
        if (columns == 0) return;
        var table = section.AddTable();
        table.Borders.Width = 0.4;
        table.Borders.Color = Colors.Gray;
        table.Format.Font.Size = 9;
        var width = (section.PageSetup.PageWidth - section.PageSetup.LeftMargin - section.PageSetup.RightMargin) / columns;
        for (var i = 0; i < columns; i++) table.AddColumn(width);
        foreach (var r in rows)
        {
            var row = table.AddRow();
            if (r.IsHeader) { row.HeadingFormat = true; row.Format.Font.Bold = true; row.Shading.Color = Color.FromRgb(0xE8, 0xEE, 0xF7); }
            for (var i = 0; i < r.Count && i < columns; i++)
                foreach (var b in (MdTableCell)r[i])
                    if (b is MdParagraph cp) Inlines(row.Cells[i].AddParagraph(), cp.Inline, null);
        }
        section.AddParagraph().Format.SpaceAfter = Unit.FromPoint(4);
    }

    private static void Inlines(Paragraph para, ContainerInline? container, string? style)
    {
        if (style is not null) para.Style = style;
        if (container is null) return;
        foreach (var inline in container) AddInline(para, inline, bold: false, italic: false);
    }

    private static void AddInline(Paragraph para, Inline inline, bool bold, bool italic)
    {
        switch (inline)
        {
            case LiteralInline lit:
                Text(para, lit.Content.ToString(), bold, italic);
                break;
            case CodeInline code:
            {
                var f = para.AddFormattedText(code.Content);
                f.Font.Name = "Courier New";
                break;
            }
            case LineBreakInline:
                para.AddLineBreak();
                break;
            case EmphasisInline em:
            {
                var strong = em.DelimiterCount >= 2;
                foreach (var child in em) AddInline(para, child, bold || strong, italic || !strong);
                break;
            }
            case LinkInline link:
                foreach (var child in link) AddInline(para, child, bold, italic);
                break;
            case ContainerInline c:
                foreach (var child in c) AddInline(para, child, bold, italic);
                break;
            case HtmlInline or HtmlEntityInline:
                Text(para, inline is HtmlEntityInline e ? e.Transcoded.ToString() : "", bold, italic);
                break;
        }
    }

    private static void Text(Paragraph para, string text, bool bold, bool italic)
    {
        if (text.Length == 0) return;
        if (!bold && !italic) { para.AddText(text); return; }
        var f = para.AddFormattedText(text);
        f.Bold = bold;
        f.Italic = italic;
    }
}
