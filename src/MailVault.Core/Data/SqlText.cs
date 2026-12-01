namespace MailVault.Core.Data;

/// <summary>Shared SQL text helpers.</summary>
public static class SqlText
{
    /// <summary>
    /// The final KEEP(0)/DELETE(1) decision of an assessment: manual choice, else a retention rule, else the AI score against
    /// the threshold. Every query uses these constants so the order never drifts and the text matches the expression
    /// indexes ix_assess_disp / ix_assess_search (StateDatabase v13). Null = not decided yet.
    /// </summary>
    public const string Final = "COALESCE(override_disposition, rule_disposition, ai_disposition)";
    /// <inheritdoc cref="Final"/> For an assessment aliased <c>a</c>.
    public const string FinalA = "COALESCE(a.override_disposition, a.rule_disposition, a.ai_disposition)";
    /// <inheritdoc cref="Final"/> For an assessment aliased <c>x</c>.
    public const string FinalX = "COALESCE(x.override_disposition, x.rule_disposition, x.ai_disposition)";
    /// <summary><see cref="FinalA"/> with an undecided email counted as KEEP (exports and holds keep what is not decided).</summary>
    public const string FinalAOrKeep = "COALESCE(a.override_disposition, a.rule_disposition, a.ai_disposition, 0)";

    /// <summary>
    /// "contains" pattern for <c>LIKE @p ESCAPE '!'</c>: % and _ typed by the user match themselves, not any text
    /// (a client named "A_B" must not also match "AxB").
    /// </summary>
    public static string Contains(string value) =>
        "%" + value.Trim().Replace("!", "!!").Replace("%", "!%").Replace("_", "!_") + "%";
}
