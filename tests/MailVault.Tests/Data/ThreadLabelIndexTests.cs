using MailVault.Core.Data;
using MailVault.Core.Domain;

namespace MailVault.Tests.Data;

/// <summary>Client / project / topic choices that depend on the group and on the chosen clients.</summary>
public class ThreadLabelIndexTests
{
    private static ThreadLabelCombo C(ThreadGroup g, string client = "", string project = "", string topic = "", int n = 1) =>
        new() { Group = g, Client = client, Project = project, Topic = topic, Threads = n };

    private static readonly ThreadLabelIndex Index = new(
    [
        C(ThreadGroup.Client, "Delta", "Chung", n: 3),
        C(ThreadGroup.Client, "Delta", "Audit 2024", n: 2),
        C(ThreadGroup.Client, "ABC", "Payroll", n: 4),
        C(ThreadGroup.Project, "Delta", "DD Phoenix", n: 5),
        C(ThreadGroup.Project, "", "Internal ERP", n: 1),
        C(ThreadGroup.Internal, topic: "HR", n: 6),
        C(ThreadGroup.Internal, topic: "IT", n: 2),
    ]);

    private static string[] Names(IEnumerable<LabelCount> l) => l.Select(x => x.Name).ToArray();

    [Fact]
    public void Internal_threads_have_no_client_or_project_filter_and_only_their_topics()
    {
        Assert.False(ThreadLabelIndex.ClientsApply(ThreadGroup.Internal));
        Assert.True(ThreadLabelIndex.TopicsApply(ThreadGroup.Internal));
        Assert.False(ThreadLabelIndex.TopicsApply(ThreadGroup.Client));
        Assert.True(ThreadLabelIndex.ClientsApply(null));
        Assert.Equal(["HR", "IT"], Names(Index.Topics(ThreadGroup.Internal)));
    }

    [Fact]
    public void Clients_follow_the_group_and_projects_follow_the_chosen_clients()
    {
        Assert.Equal(["ABC", "Delta"], Names(Index.Clients(ThreadGroup.Client)));
        Assert.Equal(["", "Delta"], Names(Index.Clients(ThreadGroup.Project)));

        Assert.Equal(["Audit 2024", "Chung"], Names(Index.Projects(ThreadGroup.Client, ["Delta"])));
        Assert.Equal(["Audit 2024", "Chung", "DD Phoenix"], Names(Index.Projects(null, ["delta"])));     // case-insensitive
        Assert.Equal(["Internal ERP"], Names(Index.Projects(ThreadGroup.Project, [""])));               // "no client"
        Assert.Equal(6, Index.Projects(null, []).Count);                       // none chosen = all, incl. "" (internal threads)

        var counts = Index.Clients(null).ToDictionary(l => l.Name, l => l.Threads);
        Assert.Equal(10, counts["Delta"]);
    }
}
