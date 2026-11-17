using System.Text;

namespace PstDistill.Ingestion;

/// <summary>Minimal RTF → plain text converter (fallback for RTF-only messages without PidTagBody).</summary>
internal static class RtfText
{
    private static readonly HashSet<string> SkipDestinations =
        ["fonttbl", "colortbl", "stylesheet", "info", "pict", "object", "header", "footer", "listtable", "listoverridetable", "themedata", "datastore", "xmlnstbl", "rsidtbl", "generator"];

    public static string ToText(string rtf)
    {
        Core.Text.TextNormalizer.EnsureCodePages();
        var sb = new StringBuilder(rtf.Length / 2);
        var bytes = new List<byte>();
        Encoding enc = Encoding.GetEncoding(1252);
        var skipStack = new Stack<bool>();
        bool skip = false;
        int ucSkip = 1, pendingSkip = 0;

        void FlushBytes()
        {
            if (bytes.Count == 0) return;
            sb.Append(enc.GetString(bytes.ToArray()));
            bytes.Clear();
        }

        for (int i = 0; i < rtf.Length; i++)
        {
            char c = rtf[i];
            if (c == '{') { FlushBytes(); skipStack.Push(skip); continue; }
            if (c == '}') { FlushBytes(); skip = skipStack.Count > 0 && skipStack.Pop(); continue; }
            if (c == '\\')
            {
                if (i + 1 >= rtf.Length) break;
                char n = rtf[i + 1];
                if (n == '\'' && i + 3 < rtf.Length)
                {
                    if (pendingSkip > 0) { pendingSkip--; i += 3; continue; }
                    if (!skip && byte.TryParse(rtf.AsSpan(i + 2, 2), System.Globalization.NumberStyles.HexNumber, null, out var b)) bytes.Add(b);
                    i += 3; continue;
                }
                if (n is '\\' or '{' or '}') { FlushBytes(); if (!skip) sb.Append(n); i++; continue; }
                if (n == '*') { skip = true; i++; continue; }
                if (n is '\r' or '\n') { FlushBytes(); if (!skip) sb.Append('\n'); i++; continue; }
                if (n == '~') { FlushBytes(); if (!skip) sb.Append(' '); i++; continue; }
                // control word
                int j = i + 1;
                while (j < rtf.Length && char.IsAsciiLetter(rtf[j])) j++;
                var word = rtf[(i + 1)..j];
                int k = j; bool neg = false;
                if (k < rtf.Length && rtf[k] == '-') { neg = true; k++; }
                int numStart = k;
                while (k < rtf.Length && char.IsAsciiDigit(rtf[k])) k++;
                int? num = k > numStart ? int.Parse(rtf.AsSpan(numStart, k - numStart)) * (neg ? -1 : 1) : null;
                if (k < rtf.Length && rtf[k] == ' ') k++;
                i = k - 1;

                FlushBytes();
                if (SkipDestinations.Contains(word)) { skip = true; continue; }
                switch (word)
                {
                    case "ansicpg" when num is { } cp:
                        try { enc = Encoding.GetEncoding(cp); } catch (ArgumentException) { } catch (NotSupportedException) { }
                        break;
                    case "uc": ucSkip = num ?? 1; break;
                    case "u" when num is { } u:
                        if (!skip) sb.Append((char)(u < 0 ? u + 65536 : u));
                        pendingSkip = ucSkip;
                        break;
                    case "par" or "line" or "row": if (!skip) sb.Append('\n'); break;
                    case "tab" or "cell": if (!skip) sb.Append(' '); break;
                }
                continue;
            }
            if (c is '\r' or '\n') continue;
            if (pendingSkip > 0) { pendingSkip--; continue; }
            if (!skip) { FlushBytes(); sb.Append(c); }
        }
        FlushBytes();
        return sb.ToString();
    }
}
