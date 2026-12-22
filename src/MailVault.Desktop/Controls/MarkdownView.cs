using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MdBlock = Markdig.Syntax.Block;
using MdInline = Markdig.Syntax.Inlines.Inline;
using MdTable = Markdig.Extensions.Tables.Table;
using WpfBlock = System.Windows.Documents.Block;
using WpfInline = System.Windows.Documents.Inline;
using WpfTable = System.Windows.Documents.Table;

namespace MailVault.Desktop.Controls;

/// <summary>
/// Shows Markdown (a profile) as formatted, selectable text: headings, paragraphs, bold/italic, lists, quotes, tables and
/// code. Citations such as [E12/T3] or [T3] become links that run <see cref="CitationCommand"/> with the citation text.
/// Colours come from the palette (dynamic resources), so light/dark themes apply.
/// </summary>
public sealed partial class MarkdownView : FlowDocumentScrollViewer
{
    public static readonly DependencyProperty MarkdownProperty = DependencyProperty.Register(nameof(Markdown), typeof(string), typeof(MarkdownView),
        new PropertyMetadata("", (d, _) => ((MarkdownView)d).Render()));

    public static readonly DependencyProperty CitationCommandProperty = DependencyProperty.Register(nameof(CitationCommand), typeof(ICommand), typeof(MarkdownView));

    public string Markdown
    {
        get => (string)GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    public ICommand? CitationCommand
    {
        get => (ICommand?)GetValue(CitationCommandProperty);
        set => SetValue(CitationCommandProperty, value);
    }

    [GeneratedRegex(@"\[((?:E\d+(?:/T\d+)?|T\d+)(?:[,;]\s*(?:E\d+(?:/T\d+)?|T\d+))*)\]")]
    private static partial Regex Citations();

    [GeneratedRegex(@"E\d+(?:/T\d+)?|T\d+")]
    private static partial Regex OneCitation();

    public MarkdownView()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        IsToolBarVisible = false;
        Render();
    }

    private void Render()
    {
        var doc = new FlowDocument { PagePadding = new Thickness(0, 0, 8, 0), FontSize = 14, TextAlignment = TextAlignment.Left };
        doc.SetResourceReference(FlowDocument.ForegroundProperty, "MaterialDesign.Brush.Foreground");
        doc.SetResourceReference(FlowDocument.FontFamilyProperty, "MaterialDesignFont");
        foreach (var block in Markdig.Markdown.Parse(Markdown ?? "", Core.Knowledge.MarkdownPdf.Pipeline))
            if (Convert(block) is { } b) doc.Blocks.Add(b);
        Document = doc;
    }

    private WpfBlock? Convert(MdBlock block) => block switch
    {
        HeadingBlock h => Heading(h),
        ParagraphBlock p => Para(p.Inline),
        ListBlock l => ListOf(l),
        QuoteBlock q => Quote(q),
        MdTable t => TableOf(t),
        FencedCodeBlock or CodeBlock => Code((LeafBlock)block),
        ThematicBreakBlock => Rule(),
        ContainerBlock c => SectionOf(c),
        _ => null,
    };

    private Paragraph Heading(HeadingBlock h)
    {
        var p = Para(h.Inline);
        p.FontWeight = FontWeights.SemiBold;
        p.FontSize = h.Level switch { 1 => 22, 2 => 17, _ => 15 };
        p.Margin = new Thickness(0, h.Level == 1 ? 0 : 14, 0, 6);
        p.SetResourceReference(TextElement.ForegroundProperty, "MaterialDesign.Brush.Primary");
        return p;
    }

    private Paragraph Para(ContainerInline? inlines)
    {
        var p = new Paragraph { Margin = new Thickness(0, 0, 0, 8) };
        if (inlines is not null) AddInlines(p.Inlines, inlines);
        return p;
    }

    private List ListOf(ListBlock l)
    {
        var list = new List { MarkerStyle = l.IsOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc, Margin = new Thickness(0, 0, 0, 8), Padding = new Thickness(22, 0, 0, 0) };
        if (l.IsOrdered && int.TryParse(l.OrderedStart, out var start)) list.StartIndex = start;
        foreach (var item in l.OfType<ListItemBlock>())
        {
            var li = new ListItem();
            foreach (var child in item)
                if (Convert(child) is { } b)
                {
                    if (b is Paragraph para) para.Margin = new Thickness(0, 0, 0, 3);
                    li.Blocks.Add(b);
                }
            list.ListItems.Add(li);
        }
        return list;
    }

    private Section Quote(QuoteBlock q)
    {
        var s = SectionOf(q);
        s.BorderThickness = new Thickness(3, 0, 0, 0);
        s.Padding = new Thickness(10, 2, 0, 2);
        s.Margin = new Thickness(0, 0, 0, 8);
        s.FontStyle = FontStyles.Italic;
        s.SetResourceReference(Section.BorderBrushProperty, "MaterialDesign.Brush.Primary.Light");
        s.SetResourceReference(TextElement.ForegroundProperty, "MaterialDesign.Brush.ForegroundLight");
        return s;
    }

    private Section SectionOf(ContainerBlock c)
    {
        var s = new Section();
        foreach (var child in c)
            if (Convert(child) is { } b) s.Blocks.Add(b);
        return s;
    }

    private static Paragraph Code(LeafBlock code)
    {
        var p = new Paragraph(new Run(string.Join("\n", code.Lines.Lines.Take(code.Lines.Count).Select(l => l.ToString()))))
        {
            FontFamily = new System.Windows.Media.FontFamily("Consolas"), FontSize = 13, Padding = new Thickness(8), Margin = new Thickness(0, 0, 0, 8),
        };
        p.SetResourceReference(TextElement.BackgroundProperty, "MaterialDesign.Brush.Primary.Light");
        p.SetResourceReference(TextElement.ForegroundProperty, "MaterialDesign.Brush.Primary.Light.Foreground");
        return p;
    }

    private static Paragraph Rule()
    {
        var p = new Paragraph { BorderThickness = new Thickness(0, 0, 0, 1), Margin = new Thickness(0, 4, 0, 10) };
        p.SetResourceReference(Paragraph.BorderBrushProperty, "MaterialDesign.Brush.Separator.Background");
        return p;
    }

    private WpfTable TableOf(MdTable t)
    {
        var rows = t.OfType<Markdig.Extensions.Tables.TableRow>().ToList();
        var columns = rows.Count == 0 ? 0 : rows.Max(r => r.Count);
        var table = new WpfTable { CellSpacing = 0, Margin = new Thickness(0, 0, 0, 10), BorderThickness = new Thickness(1) };
        table.SetResourceReference(WpfTable.BorderBrushProperty, "MaterialDesign.Brush.Card.Border");
        for (var i = 0; i < columns; i++) table.Columns.Add(new TableColumn());
        var group = new TableRowGroup();
        foreach (var r in rows)
        {
            var row = new System.Windows.Documents.TableRow();
            if (r.IsHeader)
            {
                row.FontWeight = FontWeights.SemiBold;
                row.SetResourceReference(TextElement.BackgroundProperty, "MaterialDesign.Brush.Primary.Light");
                row.SetResourceReference(TextElement.ForegroundProperty, "MaterialDesign.Brush.Primary.Light.Foreground");
            }
            for (var i = 0; i < columns; i++)
            {
                var cell = new System.Windows.Documents.TableCell { Padding = new Thickness(6, 3, 6, 3), BorderThickness = new Thickness(0, 0, 1, 1) };
                cell.SetResourceReference(System.Windows.Documents.TableCell.BorderBrushProperty, "MaterialDesign.Brush.Card.Border");
                if (i < r.Count)
                    foreach (var b in (Markdig.Extensions.Tables.TableCell)r[i])
                        if (Convert(b) is { } wb) { if (wb is Paragraph p) p.Margin = new Thickness(0); cell.Blocks.Add(wb); }
                row.Cells.Add(cell);
            }
            group.Rows.Add(row);
        }
        table.RowGroups.Add(group);
        return table;
    }

    /// <summary>Markdig cuts plain text at every "[": neighbouring pieces are joined again, or no citation would be recognised.</summary>
    private void AddInlines(InlineCollection target, ContainerInline container)
    {
        var text = "";
        foreach (var inline in container)
        {
            if (inline is LiteralInline lit) { text += lit.Content.ToString(); continue; }
            AddText(target, text);
            text = "";
            AddInline(target, inline);
        }
        AddText(target, text);
    }

    private void AddInline(InlineCollection target, MdInline inline)
    {
        switch (inline)
        {
            case CodeInline code:
                target.Add(new Run(code.Content) { FontFamily = new System.Windows.Media.FontFamily("Consolas") });
                break;
            case LineBreakInline lb:
                target.Add(lb.IsHard ? new LineBreak() : new Run(" "));
                break;
            case EmphasisInline em:
            {
                Span span = em.DelimiterCount >= 2 ? new Bold() : new Italic();
                AddInlines(span.Inlines, em);
                target.Add(span);
                break;
            }
            case LinkInline link:
            {
                var span = new Span();
                AddInlines(span.Inlines, link);
                target.Add(span);
                break;
            }
            case HtmlEntityInline entity:
                AddText(target, entity.Transcoded.ToString());
                break;
            case ContainerInline c:
                AddInlines(target, c);
                break;
        }
    }

    /// <summary>Plain text, with each citation inside [..] turned into a link.</summary>
    private void AddText(InlineCollection target, string text)
    {
        var at = 0;
        foreach (Match m in Citations().Matches(text))
        {
            if (m.Index > at) target.Add(new Run(text[at..m.Index]));
            target.Add(new Run("["));
            var inner = m.Groups[1].Value;
            var pos = 0;
            foreach (Match c in OneCitation().Matches(inner))
            {
                if (c.Index > pos) target.Add(new Run(inner[pos..c.Index]));
                target.Add(Link(c.Value));
                pos = c.Index + c.Length;
            }
            if (pos < inner.Length) target.Add(new Run(inner[pos..]));
            target.Add(new Run("]"));
            at = m.Index + m.Length;
        }
        if (at < text.Length) target.Add(new Run(text[at..]));
    }

    private WpfInline Link(string citation)
    {
        var link = new Hyperlink(new Run(citation)) { TextDecorations = null, Cursor = Cursors.Hand };
        link.SetResourceReference(TextElement.ForegroundProperty, "MaterialDesign.Brush.Primary");
        link.SetResourceReference(FrameworkContentElement.ToolTipProperty, "Profiles.CitationTip");
        link.Click += (_, _) =>
        {
            if (CitationCommand is { } cmd && cmd.CanExecute(citation)) cmd.Execute(citation);
        };
        return link;
    }
}
