using System.Text;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace PstDistill.Ingestion;

/// <summary>HTML → readable plain text using AngleSharp (block-aware line breaks, scripts/styles removed).</summary>
public static class HtmlText
{
    private static readonly HtmlParser Parser = new(new HtmlParserOptions { IsScripting = false });

    private static readonly HashSet<string> BlockTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "br", "tr", "li", "h1", "h2", "h3", "h4", "h5", "h6", "table", "blockquote", "pre", "hr", "ul", "ol", "section", "article",
    };

    public static string ToText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var doc = Parser.ParseDocument(html);
        foreach (var n in doc.QuerySelectorAll("script,style,head,title,meta,xml").ToList()) n.Remove();
        var sb = new StringBuilder(html.Length / 3);
        Walk(doc.Body ?? (INode)doc.DocumentElement, sb);
        return sb.ToString();
    }

    private static void Walk(INode node, StringBuilder sb)
    {
        foreach (var child in node.ChildNodes)
        {
            switch (child)
            {
                case IText t:
                    sb.Append(t.Data.Replace('\n', ' ').Replace('\r', ' '));
                    break;
                case IElement e:
                    var name = e.LocalName;
                    if (name == "br") { sb.Append('\n'); break; }
                    bool block = BlockTags.Contains(name);
                    if (block && sb.Length > 0 && sb[^1] != '\n') sb.Append('\n');
                    if (name == "td" || name == "th") sb.Append(' ');
                    if (name == "li") sb.Append("- ");
                    if (name == "hr") sb.Append("_________________________________\n");
                    Walk(e, sb);
                    if (block && sb.Length > 0 && sb[^1] != '\n') sb.Append('\n');
                    break;
            }
        }
    }
}
