using MailVault.Core.Data;
using MailVault.Core.Setup;

namespace MailVault.Core.Agent;

/// <summary>The limits of unattended runs, read from the workspace settings (<c>autorun.*</c>).</summary>
public sealed record AutorunSettings(bool Enabled, IReadOnlyList<string> Tasks, int MaxWindowPercent, int WeeklyReservePercent,
    int MaxMinutes, int MaxAgents)
{
    public static AutorunSettings Load(Repository repo)
    {
        var s = WorkspaceSettings.Read(repo, WorkspaceSettings.AutorunEnabled, WorkspaceSettings.AutorunTasks, WorkspaceSettings.AutorunMaxWindowPercent,
            WorkspaceSettings.AutorunWeeklyReservePercent, WorkspaceSettings.AutorunMaxMinutes, WorkspaceSettings.AutorunMaxAgents);
        return new(s.GetBool(WorkspaceSettings.AutorunEnabled), s.GetList(WorkspaceSettings.AutorunTasks),
            s.GetInt(WorkspaceSettings.AutorunMaxWindowPercent), s.GetInt(WorkspaceSettings.AutorunWeeklyReservePercent),
            s.GetInt(WorkspaceSettings.AutorunMaxMinutes), s.GetInt(WorkspaceSettings.AutorunMaxAgents));
    }
}

/// <summary>
/// Usage of the AI tool's plan as the agent read it (e.g. Claude Code's usage card): percent used of the current window
/// (5-hour limit) and of the week, and when the week resets. Any part may be unknown.
/// </summary>
public sealed record AutorunUsage(double? WindowPercent, double? WeeklyPercent, DateTime? WeeklyResetUtc, DateTime? WindowResetUtc = null);

/// <param name="Proceed">Whether the run may (continue to) work.</param>
/// <param name="Reason">Why not, or a caution when it may.</param>
/// <param name="StopAtWindowPercent">Stop once the window usage reaches this.</param>
/// <param name="StopAtWeeklyPercent">Stop once the weekly usage reaches this.</param>
public sealed record AutorunDecision(bool Proceed, string Reason, int StopAtWindowPercent, int StopAtWeeklyPercent, int MaxMinutes,
    int MaxAgents, IReadOnlyList<string> Tasks);

/// <summary>
/// Whether an unattended run may work now. The app cannot see the AI tool's usage: the agent reads it and passes it here,
/// so the rule lives in one tested place instead of in each scheduled prompt.
/// </summary>
public static class AutorunPolicy
{
    /// <summary>The weekly reserve is released this close to the weekly reset: unused quota would be lost anyway.</summary>
    public static readonly TimeSpan ReserveReleasedBefore = TimeSpan.FromHours(12);

    /// <summary>Weekly ceiling while the reserve is released (a small margin is always left).</summary>
    public const int ReleasedWeeklyCap = 95;

    /// <summary>Longest run while the usage is unknown.</summary>
    public const int UnknownUsageMinutes = 20;

    public static AutorunDecision Decide(AutorunSettings s, AutorunUsage? usage, DateTime nowUtc)
    {
        var weeklyCap = 100 - s.WeeklyReservePercent;
        if (usage?.WeeklyResetUtc is { } reset && reset > nowUtc && reset - nowUtc <= ReserveReleasedBefore)
            weeklyCap = Math.Max(weeklyCap, ReleasedWeeklyCap);
        AutorunDecision D(bool ok, string why, int minutes) => new(ok, why, s.MaxWindowPercent, weeklyCap, minutes, s.MaxAgents, s.Tasks);

        if (!s.Enabled) return D(false, "Unattended runs are off for this workspace (autorun.enabled = false).", 0);
        if (s.Tasks.Count == 0) return D(false, "No task is allowed for unattended runs (autorun.tasks is empty).", 0);
        if (usage?.WindowPercent is { } w && w >= s.MaxWindowPercent)
            return D(false, $"The current usage window is at {w:0}% (limit {s.MaxWindowPercent}%).", 0);
        if (usage?.WeeklyPercent is { } wk && wk >= weeklyCap)
            return D(false, $"Weekly usage is at {wk:0}% (limit {weeklyCap}% keeps {100 - weeklyCap}% for the user).", 0);
        if (usage?.WindowPercent is null && usage?.WeeklyPercent is null)
            return D(true, $"Usage unknown: run at most {Math.Min(UnknownUsageMinutes, s.MaxMinutes)} minutes with one agent's pace.",
                Math.Min(UnknownUsageMinutes, s.MaxMinutes));
        return D(true, weeklyCap > 100 - s.WeeklyReservePercent ? "Weekly reset is near: the reserve is released." : "Within limits.", s.MaxMinutes);
    }
}
