using System.Text.Json;
using MailVault.Core.Analysis;
using MailVault.Core.Agent;

namespace MailVault.Tests.Analysis;

/// <summary>Plays the agent (Claude via MCP): scores every EmailId found in a prompt.</summary>
internal static class FakeAgent
{
    public static IEnumerable<long> EmailIds(string prompt) =>
        System.Text.RegularExpressions.Regex.Matches(prompt, @"=== EmailId: (\d+) ===").Select(m => long.Parse(m.Groups[1].Value));

    public static string Analysis(string prompt, Func<long, int> score) => JsonSerializer.Serialize(new ThreadAnalysis
    {
        ProblemContext = "Khách hàng ABC gửi hồ sơ quyết toán thuế TNDN 2023 để rà soát.",
        ProfessionalExchange = ["Hồ sơ QT TNDN 2023 đã nhận", "Hạn phản hồi: 15/3/2024"],
        EmailAssessments = EmailIds(prompt).Select(id => new EmailAssessmentDto
        {
            EmailId = id, RetentionScore = score(id), Disposition = "KEEP", Rationale = "Test rationale.",
        }).ToList(),
    });

    /// <summary>Claims and submits until nothing is left; returns the prompts it received.</summary>
    public static List<string> AnalyseAll(MailVault.Core.Data.Repository repo, Func<long, int> score, Func<string, string>? tamper = null)
    {
        var bridge = new AgentBridge(repo);
        var prompts = new List<string>();
        while (bridge.Claim(20, null, "test") is { Threads.Count: > 0 } claim)
            foreach (var t in claim.Threads)
            {
                prompts.Add(t.Prompt);
                bridge.Submit(t.ThreadId, (tamper ?? (x => x))(Analysis(t.Prompt, score)));
            }
        return prompts;
    }
}
