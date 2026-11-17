using System.Text.RegularExpressions;

namespace PstDistill.Core.Threading;

public sealed class ThreadInput
{
    public long Id { get; init; }
    public string? MessageId { get; init; }
    public string? InReplyTo { get; init; }
    public string? References { get; init; }
    public string? ConversationRoot { get; init; }
    public string? Subject { get; init; }
    public string NormalizedSubject { get; init; } = "";
    public DateTime? SentUtc { get; init; }
    public IReadOnlyCollection<string> Participants { get; init; } = [];
}

/// <summary>
/// Deterministic conversation reconstruction:
/// 1) Message-ID ↔ In-Reply-To / References graph (including shared missing ancestors);
/// 2) Outlook PR_CONVERSATION_INDEX root (first 22 bytes);
/// 3) fallback for replies/forwards: same normalised subject + participant overlap + time window.
/// Returns emailId → thread key (smallest email id in the component).
/// </summary>
public static partial class ThreadBuilder
{
    public static TimeSpan FallbackWindow { get; set; } = TimeSpan.FromDays(45);
    private const int MinSubjectLength = 4;

    [GeneratedRegex(@"<[^<>\s]+>")]
    private static partial Regex MsgIdRegex();

    public static IReadOnlyList<string> ParseIds(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return [];
        var ms = MsgIdRegex().Matches(header);
        if (ms.Count == 0)
        {
            var t = header.Trim();
            return t.Length > 0 && !t.Contains(' ') ? [NormalizeId(t)] : [];
        }
        return ms.Select(m => NormalizeId(m.Value)).Distinct().ToList();
    }

    public static string NormalizeId(string id) => id.Trim().Trim('<', '>').ToLowerInvariant();

    public static Dictionary<long, long> Build(IReadOnlyList<ThreadInput> items)
    {
        var uf = new UnionFind();
        foreach (var it in items) uf.Add(it.Id);

        // 1) header graph — every Message-ID (present or missing) gets an anchor email.
        var anchor = new Dictionary<string, long>(StringComparer.Ordinal);
        void Link(string key, long id)
        {
            if (anchor.TryGetValue(key, out var other)) uf.Union(other, id);
            else anchor[key] = id;
        }
        foreach (var it in items.OrderBy(i => i.Id))
        {
            if (!string.IsNullOrWhiteSpace(it.MessageId)) Link("m:" + NormalizeId(it.MessageId), it.Id);
            foreach (var r in ParseIds(it.InReplyTo)) Link("m:" + r, it.Id);
            foreach (var r in ParseIds(it.References)) Link("m:" + r, it.Id);
        }

        // 2) Outlook conversation index root.
        foreach (var it in items)
            if (!string.IsNullOrEmpty(it.ConversationRoot)) Link("c:" + it.ConversationRoot, it.Id);

        // 3) subject fallback for replies/forwards.
        foreach (var group in items
                     .Where(i => i.NormalizedSubject.Length >= MinSubjectLength)
                     .GroupBy(i => i.NormalizedSubject, StringComparer.Ordinal))
        {
            var ordered = group.OrderBy(i => i.SentUtc ?? DateTime.MinValue).ThenBy(i => i.Id).ToList();
            for (int k = 1; k < ordered.Count; k++)
            {
                var cur = ordered[k];
                if (!Text.SubjectNormalizer.IsReplyOrForward(cur.Subject) && string.IsNullOrWhiteSpace(cur.InReplyTo)) continue;
                for (int p = k - 1; p >= 0; p--)
                {
                    var prev = ordered[p];
                    if (cur.SentUtc is { } c && prev.SentUtc is { } pv && c - pv > FallbackWindow) break;
                    if (uf.Find(prev.Id) == uf.Find(cur.Id)) break;
                    if (prev.Participants.Overlaps(cur.Participants)) { uf.Union(prev.Id, cur.Id); break; }
                }
            }
        }

        // Thread key = smallest id in component (deterministic).
        var minByRoot = new Dictionary<long, long>();
        foreach (var it in items)
        {
            var r = uf.Find(it.Id);
            minByRoot[r] = minByRoot.TryGetValue(r, out var m) ? Math.Min(m, it.Id) : it.Id;
        }
        return items.ToDictionary(i => i.Id, i => minByRoot[uf.Find(i.Id)]);
    }

    private static bool Overlaps(this IReadOnlyCollection<string> a, IReadOnlyCollection<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return false;
        var (small, large) = a.Count <= b.Count ? (a, b) : (b, a);
        var set = large as ISet<string> ?? new HashSet<string>(large, StringComparer.OrdinalIgnoreCase);
        return small.Any(set.Contains);
    }

    private sealed class UnionFind
    {
        private readonly Dictionary<long, long> _parent = [];
        private readonly Dictionary<long, int> _rank = [];
        public void Add(long x) { _parent.TryAdd(x, x); _rank.TryAdd(x, 0); }
        public long Find(long x)
        {
            var root = x;
            while (_parent[root] != root) root = _parent[root];
            while (_parent[x] != root) { var n = _parent[x]; _parent[x] = root; x = n; }
            return root;
        }
        public void Union(long a, long b)
        {
            var ra = Find(a); var rb = Find(b);
            if (ra == rb) return;
            if (_rank[ra] < _rank[rb]) (ra, rb) = (rb, ra);
            _parent[rb] = ra;
            if (_rank[ra] == _rank[rb]) _rank[ra]++;
        }
    }

    /// <summary>Hex of the 22-byte header of PR_CONVERSATION_INDEX (identifies the conversation root).</summary>
    public static string? ConversationRoot(byte[]? conversationIndex) =>
        conversationIndex is { Length: >= 22 } ? Convert.ToHexStringLower(conversationIndex.AsSpan(0, 22)) : null;
}
