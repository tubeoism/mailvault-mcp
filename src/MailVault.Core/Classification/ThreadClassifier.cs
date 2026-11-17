using System.Text.RegularExpressions;
using MailVault.Core.Domain;

namespace MailVault.Core.Classification;

public sealed record ClassificationInput(
    IReadOnlyCollection<string> ParticipantAddresses,
    string SubjectText,     // all subjects of the thread
    string BodyText,        // concatenated delta bodies (may be truncated)
    IReadOnlyCollection<string> FolderPaths,
    DateTime? FirstSentUtc = null,
    DateTime? LastSentUtc = null);

public sealed record ClassificationResult(ThreadGroup Group, string? ClientName, string? ProjectName, string? InternalTopic,
    ProjectKind? ProjectKind = null)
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
/// 1. one-off engagement (M&amp;A, DD…) — the thread names the project (keywords) or involves one of its parties during its
///    period → PROJECT, whatever the other participants (the engagement client is recorded);
/// 2. CLIENT — any participant matches a client domain; a recurring project of that client (keywords or parties in
///    period) gives the sub-folder, otherwise the thread goes to the client's general folder;
/// 3. internal PROJECT — all participants internal and subject/body matches an internal project;
/// 4. INTERNAL — everything else (topic by keyword/folder rules, default "General Internal").
/// Manual classifications are applied by the pipeline before the rules (see <c>IngestionPipeline.Classify</c>).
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
            .Where(p => !string.IsNullOrWhiteSpace(p.ProjectName) && (!string.IsNullOrWhiteSpace(p.Pattern) || p.Parties.Count > 0))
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

        // 1. ONE-OFF ENGAGEMENT — its own parties and code name beat the global client tags.
        var oneOff = BestProject(ProjectKind.OneOff, text, addresses, input, clientName: null);
        if (oneOff is not null)
            return new ClassificationResult(ThreadGroup.Project, NullIfEmpty(oneOff.ClientName), oneOff.ProjectName, null, ProjectKind.OneOff);

        // 2. CLIENT — exact-address rules beat domain rules; then the longest (most specific) domain; ties by rule order.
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
            var proj = BestProject(ProjectKind.Recurring, text, addresses, input, client.ClientName);
            return new ClassificationResult(ThreadGroup.Client, client.ClientName, proj?.ProjectName, null,
                proj is null ? null : ProjectKind.Recurring);
        }

        // 3. internal PROJECT — all (non-neutral) participants internal (when internal domains are configured).
        var relevant = addresses.Where(a => !_rules.Neutral.Any(n => AddressParser.ParticipantMatches(a, n.Pattern))).ToList();
        bool allInternal = _rules.InternalDomains.Count == 0 || relevant.Count == 0 ||
                           relevant.All(a => _rules.InternalDomains.Any(i => AddressParser.ParticipantMatches(a, i.Domain)));
        if (allInternal)
        {
            var proj = BestProject(ProjectKind.Internal, text, addresses, input, clientName: null);
            if (proj is not null) return new ClassificationResult(ThreadGroup.Project, null, proj.ProjectName, null, ProjectKind.Internal);
        }

        // 4. INTERNAL
        return new ClassificationResult(ThreadGroup.Internal, null, null, MatchTopic(text, input.FolderPaths));
    }

    /// <summary>
    /// The best matching project of a kind. A project matches by its keywords or by one of its parties taking part; when
    /// the project has a period, the thread must also fall within it. More matching parties/keywords win, then the
    /// project whose period is closest, then rule order. Recurring projects are limited to their client.
    /// </summary>
    private ProjectRule? BestProject(ProjectKind kind, string text, IReadOnlyList<string> addresses, ClassificationInput input, string? clientName)
    {
        ProjectRule? best = null;
        int bestScore = 0;
        double bestDistance = double.MaxValue;
        foreach (var (rule, match) in _projects)
        {
            if (rule.EffectiveKind != kind) continue;
            if (kind == ProjectKind.Recurring && !string.IsNullOrWhiteSpace(rule.ClientName) &&
                !string.Equals(rule.ClientName.Trim(), clientName?.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;
            if (!rule.InPeriod(input.FirstSentUtc, input.LastSentUtc)) continue;
            int score = 0;
            if (!string.IsNullOrWhiteSpace(rule.Pattern) && match(text)) score += 2;
            if (kind != ProjectKind.Internal)
                score += rule.Parties.Count(p => !string.IsNullOrWhiteSpace(p.Pattern) &&
                                                 addresses.Any(a => AddressParser.ParticipantMatches(a, p.Pattern)));
            if (score == 0) continue;
            var distance = rule.Distance(input.FirstSentUtc, input.LastSentUtc);
            if (score > bestScore || (score == bestScore && distance < bestDistance))
            {
                best = rule; bestScore = score; bestDistance = distance;
            }
        }
        return best;
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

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
        if (string.IsNullOrWhiteSpace(p.Pattern)) return _ => false;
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
