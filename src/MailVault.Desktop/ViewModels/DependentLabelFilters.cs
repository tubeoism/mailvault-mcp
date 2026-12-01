using MailVault.Core.Data;
using MailVault.Core.Domain;

namespace MailVault.Desktop.ViewModels;

/// <summary>
/// Client, project and internal-topic filters that depend on the chosen group and on each other: Internal greys out
/// client and project; Client/Project greys out the topic; the clients offered are those of the group, and the projects
/// offered are those of the applied clients. Choices that disappear are dropped from the selection.
/// </summary>
public sealed class DependentLabelFilters
{
    private ThreadLabelIndex _index = ThreadLabelIndex.Empty;
    private ThreadGroup? _group;
    private bool _loading;

    public DependentLabelFilters()
    {
        Client.Changed += () => { if (!_loading) LoadProjects(); };
        // Only one list open at a time: opening one closes the others.
        foreach (var f in new[] { Client, Project, Topic })
            f.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(MultiSelectFilter.IsOpen) || !f.IsOpen) return;
                foreach (var other in new[] { Client, Project, Topic })
                    if (!ReferenceEquals(other, f)) other.IsOpen = false;
            };
    }

    public MultiSelectFilter Client { get; } = new("Search.Clients");
    public MultiSelectFilter Project { get; } = new("Search.Projects");
    public MultiSelectFilter Topic { get; } = new("Review.Topics");

    /// <summary>Raised after Apply/Clear in any of the three drop-downs.</summary>
    public event Action? Committed
    {
        add { Client.Committed += value; Project.Committed += value; Topic.Committed += value; }
        remove { Client.Committed -= value; Project.Committed -= value; Topic.Committed -= value; }
    }

    /// <summary>New label data (after a reload). Returns true when a selection in effect was dropped.</summary>
    public bool SetIndex(ThreadLabelIndex index)
    {
        _index = index;
        return Refresh();
    }

    /// <summary>The group filter changed. Returns true when a selection in effect was dropped.</summary>
    public bool SetGroup(ThreadGroup? group)
    {
        _group = group;
        return Refresh();
    }

    private bool Refresh()
    {
        Client.IsEnabled = Project.IsEnabled = ThreadLabelIndex.ClientsApply(_group);
        Topic.IsEnabled = ThreadLabelIndex.TopicsApply(_group);
        _loading = true;
        bool pruned;
        try { pruned = Client.Load(_index.Clients(_group)); }
        finally { _loading = false; }
        pruned |= LoadProjects();
        pruned |= Topic.Load(_index.Topics(_group));
        return pruned;
    }

    private bool LoadProjects() => Project.Load(_index.Projects(_group, Client.AppliedValues));
}
