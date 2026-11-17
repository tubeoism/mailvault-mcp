using System.Text.RegularExpressions;
using PstDistill.Core.Domain;

namespace PstDistill.Core.Classification;

public sealed record ClassificationInput(
    IReadOnlyCollection<string> ParticipantAddresses,
    string SubjectText,     // all subjects of the thread
    string BodyText,        // concatenated delta bodies (may be truncated)
    IReadOnlyCollection<string> FolderPaths);

public sealed record ClassificationResult(ThreadGroup Group, string? ClientName, string? ProjectName, string? InternalTopic)
{
    public string EntityName => Group switch
    {
        ThreadGroup.Client => ClientName!,
        ThreadGroup.Project => ProjectName!,
        _ => InternalTopic ?? ThreadClassifier.DefaultInternalTopic,
    };
}

/// <summary>
/// Thread-level precedence decision tree:
/// 1. CLIENT  — any participant matches a client domain (also tags ProjectName if a project rule matches);
/// 2. PROJECT — all participants internal and subject/body matches a project rule;
/// 3. INTERNAL — everything else (topic by keyword/folder rules, default "General Internal").
/// Threads with external participants that match no client domain fall through to PROJECT/INTERNAL rules
/// as well, so every thread receives exactly one group.
/// </summary>
public sealed class ThreadClassifier
{
    public const string DefaultInternalTopic = "General Internal";

    private readonly RuleSet _rules;
    private readonly List<(ProjectRule Rule, Func<string, bool> Match)> _projects;
    private readonly List<(InternalTopicRule Rule, string[] Keywords, string[] FolderKeywords)> _topics;

    public ThreadClassifier(RuleSet rules)
    {
        _rules = rules;
        _projects = rules.Projects
            .Where(p => !string.IsNullOrWhiteSpace(p.ProjectName) && !string.IsNullOrWhiteSpace(p.Pattern))
            .Select(p => (p, BuildMatcher(p)))
            .ToList();
        _topics = rules.InternalTopics
            .Where(t => !string.IsNullOrWhiteSpace(t.Topic))
            .Select(t => (t, SplitKeywords(t.Keywords), SplitKeywords(t.FolderKeywords)))
            .ToList();
    }

    public ClassificationResult Classify(ClassificationInput input)
    {
        var addresses = input.ParticipantAddresses
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => a.Trim().ToLowerInvariant())
            .Distinct()
            .ToList();

        var text = input.SubjectText + '\n' + input.BodyText;

        // 1. CLIENT — exact-address rules beat domain rules; then the longest (most specific) domain; ties by rule order.
        var client = _rules.ClientDomains
            .Where(c => !string.IsNullOrWhiteSpace(c.Domain) && !string.IsNullOrWhiteSpace(c.ClientName))
            .Select((c, idx) => (c, idx))
            .Where(x => addresses.Any(a => AddressParser.ParticipantMatches(a, x.c.Domain)))
            .OrderByDescending(x => AddressParser.IsAddressPattern(x.c.Domain))
            .ThenByDescending(x => x.c.Domain.Trim().Length).ThenBy(x => x.idx)
            .Select(x => x.c)
            .FirstOrDefault();
        if (client is not null)
        {
            var proj = MatchProject(text, client.ClientName);
            return new ClassificationResult(ThreadGroup.Client, client.ClientName, proj, null);
        }

        // 2. PROJECT — all (non-neutral) participants internal (when internal domains are configured).
        var relevant = addresses.Where(a => !_rules.Neutral.Any(n => AddressParser.ParticipantMatches(a, n.Pattern))).ToList();
        bool allInternal = _rules.InternalDomains.Count == 0 || relevant.Count == 0 ||
                           relevant.All(a => _rules.InternalDomains.Any(i => AddressParser.ParticipantMatches(a, i.Domain)));
        if (allInternal)
        {
            var proj = MatchProject(text, null);
            if (proj is not null) return new ClassificationResult(ThreadGroup.Project, null, proj, null);
        }

        // 3. INTERNAL
        return new ClassificationResult(ThreadGroup.Internal, null, null, MatchTopic(text, input.FolderPaths));
    }

    private string? MatchProject(string text, string? clientName)
    {
        foreach (var (rule, match) in _projects)
        {
            if (!string.IsNullOrWhiteSpace(rule.ClientName) &&
                !string.Equals(rule.ClientName, clientName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (match(text)) return rule.ProjectName;
        }
        return null;
    }

    private string MatchTopic(string text, IReadOnlyCollection<string> folders)
    {
        foreach (var (rule, kws, fkws) in _topics)
        {
            if (fkws.Length > 0 && folders.Any(f => fkws.Any(k => f.Contains(k, StringComparison.OrdinalIgnoreCase))))
                return rule.Topic;
            if (kws.Length > 0 && kws.Any(k => ContainsWord(text, k)))
                return rule.Topic;
        }
        return DefaultInternalTopic;
    }

    private static Func<string, bool> BuildMatcher(ProjectRule p)
    {
        if (p.IsRegex)
        {
            try
            {
                var rx = new Regex(p.Pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
                return s =>
                {
                    try { return rx.IsMatch(s); }
                    catch (RegexMatchTimeoutException) { return false; }
                };
            }
            catch (ArgumentException) { return _ => false; } // invalid user regex never matches
        }
        var kws = SplitKeywords(p.Pattern);
        return s => kws.Any(k => ContainsWord(s, k));
    }

    internal static string[] SplitKeywords(string? s) =>
        string.IsNullOrWhiteSpace(s)
            ? []
            : s.Split([',', ';', '\n', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
               .Select(Text.TextNormalizer.Nfc).ToArray();

    /// <summary>Case-insensitive keyword match with word boundaries (Unicode-aware, works for Vietnamese).</summary>
    internal static bool ContainsWord(string text, string keyword)
    {
        if (keyword.Length == 0) return false;
        int idx = 0;
        while ((idx = text.IndexOf(keyword, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            bool startOk = idx == 0 || !char.IsLetterOrDigit(text[idx - 1]);
            int end = idx + keyword.Length;
            bool endOk = end >= text.Length || !char.IsLetterOrDigit(text[end]);
            if (startOk && endOk) return true;
            idx = end;
        }
        return false;
    }
}
