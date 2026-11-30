using MailVault.Core.Domain;

namespace MailVault.Core.Data;

/// <summary>One (group, client, project, internal topic) combination on threads and how many threads carry it ("" = no label).</summary>
public sealed class ThreadLabelCombo
{
    public ThreadGroup Group { get; set; }
    public string Client { get; set; } = "";
    public string Project { get; set; } = "";
    public string Topic { get; set; } = "";
    public int Threads { get; set; }
}

/// <summary>
/// The label choices of filters that depend on each other: which clients exist in a group, which projects belong to the
/// chosen clients, which topics exist in a group. Built from one grouped query, computed in memory.
/// </summary>
public sealed class ThreadLabelIndex(IReadOnlyList<ThreadLabelCombo> combos)
{
    public static readonly ThreadLabelIndex Empty = new([]);

    public IReadOnlyList<ThreadLabelCombo> Combos { get; } = combos;

    /// <summary>Whether the client / project filters mean anything for <paramref name="group"/> (not for Internal).</summary>
    public static bool ClientsApply(ThreadGroup? group) => group is null or ThreadGroup.Client or ThreadGroup.Project;

    /// <summary>Whether the internal-topic filter means anything for <paramref name="group"/> (All or Internal).</summary>
    public static bool TopicsApply(ThreadGroup? group) => group is null or ThreadGroup.Internal;

    private IEnumerable<ThreadLabelCombo> In(ThreadGroup? group) => group is null ? Combos : Combos.Where(c => c.Group == group);

    public IReadOnlyList<LabelCount> Clients(ThreadGroup? group) => Count(In(group), c => c.Client);

    /// <summary>Projects of the group; when clients are chosen, only the projects of those clients ("" in the list = threads without a client).</summary>
    public IReadOnlyList<LabelCount> Projects(ThreadGroup? group, IReadOnlyCollection<string>? clients)
    {
        var rows = In(group);
        if (clients is { Count: > 0 })
        {
            var set = new HashSet<string>(clients, StringComparer.OrdinalIgnoreCase);
            rows = rows.Where(c => set.Contains(c.Client));
        }
        return Count(rows, c => c.Project);
    }

    public IReadOnlyList<LabelCount> Topics(ThreadGroup? group) => Count(In(group), c => c.Topic);

    private static List<LabelCount> Count(IEnumerable<ThreadLabelCombo> rows, Func<ThreadLabelCombo, string> key) =>
        rows.GroupBy(key, StringComparer.OrdinalIgnoreCase)
            .Select(g => new LabelCount { Name = g.Key, Threads = g.Sum(x => x.Threads) })
            .OrderBy(l => l.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
}
