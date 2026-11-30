using Dapper;
using MailVault.Core.Data;
using MailVault.Core.Domain;

namespace MailVault.Core.Export;

/// <summary>
/// One branch of the classification tree chosen for export: a group and the folder levels below it
/// (CLIENT/&lt;client&gt;/&lt;project | Chung&gt;, PROJECT/&lt;project&gt;, INTERNAL/&lt;topic&gt;). An empty path is the whole group.
/// </summary>
public sealed record ExportScopeItem(ThreadGroup Group, IReadOnlyList<string> Path)
{
    /// <summary>Whether the thread lies in this branch (same group, folder levels start with <see cref="Path"/>).</summary>
    public bool Contains(ThreadRecord t)
    {
        if (t.Group != Group) return false;
        var folders = t.EntityFolders;
        if (Path.Count > folders.Count) return false;
        for (int i = 0; i < Path.Count; i++)
            if (!string.Equals(Path[i], folders[i], StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    /// <summary>"CLIENT/Acme/Chung" (the form MCP and CLI take).</summary>
    public override string ToString() => string.Join("/", [Group.ToString().ToUpperInvariant(), .. Path]);

    /// <summary>Parses "GROUP[/level[/level]]"; several separated by ';'. Null or blank = everything.</summary>
    public static IReadOnlyList<ExportScopeItem>? ParseList(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var items = new List<ExportScopeItem>();
        foreach (var part in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var bits = part.Split('/', StringSplitOptions.TrimEntries);
            if (!Enum.TryParse<ThreadGroup>(bits[0], ignoreCase: true, out var g) || !Enum.IsDefined(g))
                throw new ArgumentException($"Unknown group '{bits[0]}' in scope '{part}': use CLIENT, PROJECT, INTERNAL or UNCLASSIFIED.");
            items.Add(new ExportScopeItem(g, bits.Skip(1).Where(b => b.Length > 0).ToList()));
        }
        return items.Count == 0 ? null : items;
    }

    /// <summary>True when the thread is in any of <paramref name="scope"/> (null = everything).</summary>
    public static bool InScope(ThreadRecord t, IReadOnlyList<ExportScopeItem>? scope) => scope is null || scope.Any(s => s.Contains(t));
}

/// <summary>One node of the classification tree offered for export, with the number of threads below it.</summary>
public sealed record ExportTreeNode(ThreadGroup Group, IReadOnlyList<string> Path, string Name, int Threads, IReadOnlyList<ExportTreeNode> Children);

public static class ExportTree
{
    /// <summary>The classification tree of all threads: group → client / project / topic → (clients) project or "Chung".</summary>
    public static IReadOnlyList<ExportTreeNode> Build(Repository repo)
    {
        using var perfScope = Diagnostics.Perf.Measure("ExportTree.Build");
        using var c = repo.Db.Open();
        // Only the label columns: building the folder names needs nothing else.
        var threads = c.Query<ThreadRecord>("""SELECT "group", client_name, project_name, project_kind, internal_topic FROM threads""").ToList();
        return Build(threads);
    }

    public static IReadOnlyList<ExportTreeNode> Build(IEnumerable<ThreadRecord> threads)
    {
        var paths = threads.Select(t => (t.Group, Folders: t.EntityFolders)).ToList();
        return paths.GroupBy(p => p.Group).OrderBy(g => g.Key == ThreadGroup.Unclassified ? 9 : (int)g.Key)
            .Select(g => Node(g.Key, [], g.Key.ToString().ToUpperInvariant(), g.Select(p => p.Folders).ToList()))
            .ToList();
    }

    private static ExportTreeNode Node(ThreadGroup group, IReadOnlyList<string> path, string name, List<IReadOnlyList<string>> below)
    {
        var depth = path.Count;
        var children = below.Where(f => f.Count > depth)
            .GroupBy(f => f[depth], StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase)
            .Select(g => Node(group, [.. path, g.Key], g.Key, g.ToList()))
            .ToList();
        // A group whose only level is the same name (UNCLASSIFIED → "Unclassified") needs no child.
        if (depth == 0 && group == ThreadGroup.Unclassified) children = [];
        return new ExportTreeNode(group, path, name, below.Count, children);
    }
}
