namespace MailVault.Core.Data;

/// <summary>Shared SQL text helpers.</summary>
public static class SqlText
{
    /// <summary>
    /// "contains" pattern for <c>LIKE @p ESCAPE '!'</c>: % and _ typed by the user match themselves, not any text
    /// (a client named "A_B" must not also match "AxB").
    /// </summary>
    public static string Contains(string value) =>
        "%" + value.Trim().Replace("!", "!!").Replace("%", "!%").Replace("_", "!_") + "%";
}
