using MailVault.Core.Analysis;
using MailVault.Core.Domain;

namespace MailVault.Core.Agent;

public sealed partial class WorkspaceOperations
{
    /// <summary>Retention rules and the scoring criteria the AI uses (custom wording of the levels, extra criteria).</summary>
    public object ListRetentionRules()
    {
        var rubric = AnalysisRubric.Load(repo);
        return new
        {
            Order = "manual override > retention rule (always keep wins over always delete) > AI score vs threshold",
            Threshold = new AnalysisService(repo).Threshold,
            Rules = RetentionRules.List(repo).Select(r => new
            {
                r.Id, Action = r.Action == Disposition.Keep ? "KEEP" : "DELETE", r.Kind, r.Value, r.Note,
            }),
            Rubric = new
            {
                Levels = Enumerable.Range(1, 5).Select(i => new { Score = i, Meaning = rubric.Level(i), Custom = !string.IsNullOrWhiteSpace(rubric.Levels[i - 1]) }),
                rubric.Extra,
                PromptVersion = AnalysisPrompt.EffectiveVersion(rubric),
            },
        };
    }

    /// <summary>Adds an always-keep / always-delete rule and re-applies the rules to every scored email.</summary>
    public object SetRetentionRule(string action, string kind, string? value, string? note)
    {
        var a = (action ?? "").Trim().ToUpperInvariant() switch
        {
            "KEEP" => Disposition.Keep,
            "DELETE" => Disposition.Delete,
            _ => throw new ArgumentException("action must be KEEP or DELETE."),
        };
        var rule = RetentionRules.Add(repo, a, kind, value, note);
        return new { rule.Id, Action = a == Disposition.Keep ? "KEEP" : "DELETE", rule.Kind, rule.Value, Stats = repo.GetStats() };
    }

    /// <summary>Puts back in the AI queue every analysed thread scored under other criteria than the current ones.</summary>
    public int RequeueOtherCriteria()
    {
        var version = AnalysisPrompt.EffectiveVersion(AnalysisRubric.Load(repo));
        return Data.SqliteBusy.Retry(() =>
        {
            using var c = repo.Db.Open();
            using var tx = c.BeginTransaction();
            var n = Dapper.SqlMapper.Execute(c, """
                UPDATE threads SET analysis_status=0, problem_context=NULL, professional_exchange_json=NULL, analysis_error=NULL
                WHERE analysis_status=2 AND COALESCE(prompt_version,'') <> @version
                """, new { version }, tx);
            Data.Repository.Audit(c, tx, "analysis.reanalyze", "threads", "criteria", $"{n} thread(s) scored under other criteria");
            tx.Commit();
            return n;
        });
    }

    public object RemoveRetentionRule(long id)
    {
        if (!RetentionRules.Remove(repo, id)) throw new ArgumentException($"Retention rule {id} not found.");
        return new { Removed = id, Stats = repo.GetStats() };
    }
}
