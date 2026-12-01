using System.Globalization;

namespace MailVault.Core.Search;

/// <summary>
/// Dates typed by a user or an agent: yyyy, yyyy-MM or yyyy-MM-dd (UTC). One parser for every filter, so "to=2024" means the
/// whole of 2024 everywhere, and a malformed date is an error rather than a silently ignored filter.
/// </summary>
public static class Period
{
    /// <summary>First day of the period, or null when empty.</summary>
    public static DateTime? Start(string? s) =>
        string.IsNullOrWhiteSpace(s) ? null
        : DateTime.TryParseExact(s.Trim(), ["yyyy-MM-dd", "yyyy-MM", "yyyy"], CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d)
            ? DateTime.SpecifyKind(d, DateTimeKind.Utc)
            : throw new ArgumentException($"Date '{s}' must be yyyy-MM-dd, yyyy-MM or yyyy.");

    /// <summary>Last day the period covers (2024 → 2024-12-31, 2024-03 → 2024-03-31), or null when empty.</summary>
    public static DateTime? LastDay(string? s)
    {
        if (Start(s) is not { } d) return null;
        var t = s!.Trim();
        return t.Length == 4 ? d.AddYears(1).AddDays(-1) : t.Length == 7 ? d.AddMonths(1).AddDays(-1) : d;
    }
}
