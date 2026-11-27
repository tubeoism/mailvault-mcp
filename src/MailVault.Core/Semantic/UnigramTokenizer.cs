using System.Text;
using System.Text.Json;

namespace MailVault.Core.Semantic;

/// <summary>
/// SentencePiece Unigram tokenizer read from a Hugging Face <c>tokenizer.json</c> (the format of XLM-RoBERTa based models
/// such as multilingual-e5): NFKC normalisation, "▁" word prefix (Metaspace), Viterbi segmentation over the vocabulary
/// scores, then <c>&lt;s&gt; … &lt;/s&gt;</c>. Ids come straight from the file, so they match the model.
/// </summary>
public sealed class UnigramTokenizer
{
    public const char Space = '▁';
    private readonly Dictionary<string, (int Id, double Score)> _vocab;
    private readonly Dictionary<string, (int Id, double Score)>.AlternateLookup<ReadOnlySpan<char>> _lookup;
    private readonly int _maxPiece;
    private readonly double _unkScore;

    public int UnkId { get; }
    public int BosId { get; }
    public int EosId { get; }
    public int PadId { get; }

    private UnigramTokenizer(List<(string Piece, double Score)> vocab, int unkId)
    {
        _vocab = new Dictionary<string, (int, double)>(vocab.Count, StringComparer.Ordinal);
        for (int i = 0; i < vocab.Count; i++) _vocab.TryAdd(vocab[i].Piece, (i, vocab[i].Score));
        _lookup = _vocab.GetAlternateLookup<ReadOnlySpan<char>>();
        _maxPiece = vocab.Max(v => v.Piece.Length);
        _unkScore = vocab.Min(v => v.Score) - 10;
        UnkId = unkId;
        BosId = Id("<s>", 0);
        EosId = Id("</s>", 2);
        PadId = Id("<pad>", 1);
    }

    private int Id(string piece, int fallback) => _vocab.TryGetValue(piece, out var v) ? v.Id : fallback;

    public static UnigramTokenizer Load(string tokenizerJson)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(tokenizerJson));
        var model = doc.RootElement.GetProperty("model");
        if (model.TryGetProperty("type", out var t) && t.GetString() != "Unigram")
            throw new InvalidOperationException($"tokenizer.json uses a '{t.GetString()}' model; only Unigram (SentencePiece) tokenizers are supported.");
        var vocab = new List<(string, double)>();
        foreach (var e in model.GetProperty("vocab").EnumerateArray())
            vocab.Add((e[0].GetString()!, e[1].GetDouble()));
        var unk = model.TryGetProperty("unk_id", out var u) && u.ValueKind == JsonValueKind.Number ? u.GetInt32() : 3;
        return new UnigramTokenizer(vocab, unk);
    }

    /// <summary>Token ids with &lt;s&gt; and &lt;/s&gt;, truncated to <paramref name="maxLength"/> in total.</summary>
    public int[] Encode(string text, int maxLength = 512)
    {
        var ids = new List<int>(64) { BosId };
        var normalized = Normalize(text);
        foreach (var word in normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            Segment(Space + word, ids);
            if (ids.Count >= maxLength - 1) break;
        }
        if (ids.Count > maxLength - 1) ids.RemoveRange(maxLength - 1, ids.Count - (maxLength - 1));
        ids.Add(EosId);
        return ids.ToArray();
    }

    internal static string Normalize(string text)
    {
        var s = (text ?? "").Normalize(NormalizationForm.FormKC);
        var sb = new StringBuilder(s.Length);
        var space = false;
        foreach (var ch in s)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch)) { space = true; continue; }
            if (space && sb.Length > 0) sb.Append(' ');
            space = false;
            sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>Viterbi: the segmentation of <paramref name="s"/> with the highest total score; unknown characters → unk.</summary>
    private void Segment(string s, List<int> output)
    {
        var n = s.Length;
        var best = new double[n + 1];
        var from = new int[n + 1];
        var piece = new int[n + 1];
        Array.Fill(best, double.NegativeInfinity);
        best[0] = 0;
        var span = s.AsSpan();
        for (int i = 0; i < n; i++)
        {
            if (double.IsNegativeInfinity(best[i])) continue;
            var matched = false;
            for (int len = 1; len <= _maxPiece && i + len <= n; len++)
            {
                if (!_lookup.TryGetValue(span.Slice(i, len), out var v)) continue;
                matched = true;
                var score = best[i] + v.Score;
                if (score > best[i + len]) { best[i + len] = score; from[i + len] = i; piece[i + len] = v.Id; }
            }
            if (!matched || double.IsNegativeInfinity(best[i + 1]))
            {
                var len = char.IsHighSurrogate(s[i]) && i + 1 < n ? 2 : 1;
                var score = best[i] + _unkScore;
                if (score > best[i + len]) { best[i + len] = score; from[i + len] = i; piece[i + len] = UnkId; }
            }
        }
        var stack = new Stack<int>();
        for (int pos = n; pos > 0; pos = from[pos]) stack.Push(piece[pos]);
        var last = -1;
        while (stack.Count > 0)
        {
            var id = stack.Pop();
            if (id == UnkId && last == UnkId) continue;   // consecutive unknown characters collapse, as SentencePiece does
            output.Add(id);
            last = id;
        }
    }
}
