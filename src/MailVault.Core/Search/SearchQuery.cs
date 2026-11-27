using System.Text;
using System.Text.RegularExpressions;

namespace MailVault.Core.Search;

/// <summary>
/// Turns what a person types into a safe FTS5 expression. Supported: words (all must match), "exact phrases",
/// <c>OR</c> between two items, <c>-word</c> to exclude, <c>word*</c> for a prefix. Everything else is quoted, so user text
/// can never inject FTS syntax. Accents are folded by the index (<c>remove_diacritics</c>), so "hop dong" finds "hợp đồng";
/// because "đ" is a letter of its own (not d + accent), a word typed with "d" also matches the same word written with "đ".
/// </summary>
public static partial class SearchQuery
{
    private const int MaxVariants = 8;

    public static string Build(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) throw new ArgumentException("Type something to search for.");
        var positives = new List<string>();
        var negatives = new List<string>();
        var orNext = false;
        foreach (Match m in Token().Matches(input.Trim()))
        {
            var raw = m.Value;
            if (raw == "OR") { orNext = positives.Count > 0; continue; }
            var negative = raw.Length > 1 && raw[0] == '-';
            if (negative) raw = raw[1..];
            var item = Item(raw);
            if (item is null) continue;
            if (negative) { negatives.Add(item); continue; }
            if (orNext) positives[^1] = $"({positives[^1].TrimStart('(').TrimEnd(')')} OR {item})";
            else positives.Add(item);
            orNext = false;
        }
        if (positives.Count == 0)
            throw new ArgumentException(negatives.Count > 0 ? "Add at least one word to find (exclusions alone are not enough)." : "Type something to search for.");
        var sb = new StringBuilder(string.Join(" AND ", positives));
        if (negatives.Count > 0) sb.Insert(0, '(').Append(") NOT (").Append(string.Join(" OR ", negatives)).Append(')');
        return sb.ToString();
    }

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "và", "của", "là", "có", "cho", "các", "những", "được", "với", "trong", "không", "thì", "này", "đã", "về", "khi", "như",
        "để", "một", "nào", "gì", "thế", "sao", "ta", "mình", "chúng", "tôi", "bạn", "anh", "chị", "em", "đó", "ra", "làm", "hay",
        "the", "a", "an", "of", "to", "and", "in", "for", "is", "on", "how", "what", "did", "we", "our", "with", "about", "was", "were",
    };

    /// <summary>
    /// For a question in natural language: any of its words may match (OR), ranked by BM25, ignoring very common words.
    /// "Phrases" are kept as phrases.
    /// </summary>
    public static string BuildAny(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) throw new ArgumentException("Ask something to look for.");
        var items = new List<string>();
        foreach (Match m in Token().Matches(input.Trim()))
        {
            var raw = m.Value.TrimStart('-');
            if (raw == "OR" || StopWords.Contains(raw.Trim('"', '?', '.', ',', '!', ':', ';'))) continue;
            var trimmed = raw.StartsWith('"') ? raw : raw.Trim('?', '.', ',', '!', ':', ';', '(', ')');
            if (trimmed.Length < 2) continue;
            if (Item(trimmed) is { } item && !items.Contains(item)) items.Add(item);
        }
        if (items.Count == 0) throw new ArgumentException("The question has no searchable words.");
        return string.Join(" OR ", items);
    }

    private static string? Item(string raw)
    {
        var prefix = raw.EndsWith('*');
        if (prefix) raw = raw.TrimEnd('*');
        if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"') raw = raw[1..^1];
        raw = raw.Trim('"');
        if (!raw.Any(char.IsLetterOrDigit)) return null;
        var star = prefix ? "*" : "";
        var variants = Variants(raw.ToLowerInvariant());
        var quoted = variants.Select(v => $"\"{v.Replace("\"", "\"\"")}\"{star}").ToList();
        return quoted.Count == 1 ? quoted[0] : "(" + string.Join(" OR ", quoted) + ")";
    }

    /// <summary>The text itself plus the spellings with "đ" for each "d" (capped).</summary>
    private static List<string> Variants(string word)
    {
        var list = new List<string> { word };
        if (!word.Contains('d')) return list;
        for (int i = 0; i < word.Length && list.Count < MaxVariants; i++)
        {
            if (word[i] != 'd') continue;
            foreach (var v in list.ToList())
            {
                if (list.Count >= MaxVariants) break;
                list.Add(string.Concat(v.AsSpan(0, i), "đ", v.AsSpan(i + 1)));
            }
        }
        return list;
    }

    [GeneratedRegex("""-?"[^"]*"\*?|\S+""")]
    private static partial Regex Token();
}
