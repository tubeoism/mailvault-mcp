using System.Text.RegularExpressions;

namespace PstDistill.Core.Domain;

public static partial class AddressParser
{
    [GeneratedRegex(@"[A-Za-z0-9._%+'\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex EmailRegex();

    /// <summary>Extracts lower-cased SMTP addresses from a free-form recipient list.</summary>
    public static IEnumerable<string> ExtractAddresses(string? list)
    {
        if (string.IsNullOrWhiteSpace(list)) yield break;
        foreach (Match m in EmailRegex().Matches(list))
            yield return m.Value.ToLowerInvariant();
    }

    public static string? Domain(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) return null;
        var at = address.LastIndexOf('@');
        return at < 0 ? null : address[(at + 1)..].Trim().TrimEnd('>').ToLowerInvariant();
    }

    /// <summary>True when <paramref name="domain"/> equals <paramref name="ruleDomain"/> or is a sub-domain of it.</summary>
    public static bool DomainMatches(string? domain, string ruleDomain)
    {
        if (string.IsNullOrEmpty(domain)) return false;
        var rule = ruleDomain.Trim().TrimStart('@', '*', '.').ToLowerInvariant();
        if (rule.Length == 0) return false;
        return domain == rule || domain.EndsWith("." + rule, StringComparison.Ordinal);
    }

    /// <summary>Rule pattern is either a full address (exact match) or a domain (domain/sub-domain match).</summary>
    public static bool ParticipantMatches(string address, string pattern)
    {
        var p = pattern.Trim();
        if (p.Length == 0) return false;
        return p.Contains('@') && !p.StartsWith('@')
            ? string.Equals(address.Trim(), p, StringComparison.OrdinalIgnoreCase)
            : DomainMatches(Domain(address), p);
    }

    public static bool IsAddressPattern(string pattern) => pattern.Trim() is var p && p.Contains('@') && !p.StartsWith('@');

    public static bool IsSmtp(string? address) => address is not null && EmailRegex().IsMatch(address);
}
