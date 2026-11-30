using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using MailVault.Core.Domain;
using MailVault.Core.Export;
using MailVault.Desktop.Services;

namespace MailVault.Desktop.ViewModels;

/// <summary>
/// A node of the classification tree on the export page, with a three-state check box: ticking a node ticks everything
/// below it; a parent shows "partly" when only some children are ticked.
/// </summary>
public sealed partial class ExportTreeItem : ObservableObject
{
    private bool _syncing;

    public ExportTreeItem(ExportTreeNode node, ExportTreeItem? parent)
    {
        Node = node;
        Parent = parent;
        foreach (var c in node.Children) Children.Add(new ExportTreeItem(c, this));
    }

    public ExportTreeNode Node { get; }
    public ExportTreeItem? Parent { get; }
    public ObservableCollection<ExportTreeItem> Children { get; } = [];

    public string Name => Node.Path.Count == 0 ? GroupName(Node.Group) : Node.Name;
    public int Threads => Node.Threads;

    /// <summary>true = all below, false = none, null = some.</summary>
    [ObservableProperty] public partial bool? IsChecked { get; set; } = true;

    [ObservableProperty] public partial bool IsExpanded { get; set; }

    /// <summary>Raised on the root after any tick in its branch.</summary>
    public event Action? Changed;

    private static string GroupName(ThreadGroup g) => g switch
    {
        ThreadGroup.Client => Loc.T("Group.Client"),
        ThreadGroup.Project => Loc.T("Group.Project"),
        ThreadGroup.Internal => Loc.T("Group.Internal"),
        _ => Loc.T("Group.Unclassified"),
    };

    partial void OnIsCheckedChanged(bool? value)
    {
        if (_syncing) return;
        // A click on a "partly" box (null) means "tick all".
        if (value is null) { IsChecked = true; return; }
        foreach (var c in Children) c.SetDown(value.Value);
        Parent?.SyncUp();
        Root.Changed?.Invoke();
    }

    private ExportTreeItem Root => Parent?.Root ?? this;

    private void SetDown(bool value)
    {
        _syncing = true;
        IsChecked = value;
        _syncing = false;
        foreach (var c in Children) c.SetDown(value);
    }

    private void SyncUp()
    {
        var state = Children.All(c => c.IsChecked == true) ? true : Children.All(c => c.IsChecked == false) ? false : (bool?)null;
        _syncing = true;
        IsChecked = state;
        _syncing = false;
        Parent?.SyncUp();
    }

    /// <summary>The smallest set of branches that covers what is ticked below this node.</summary>
    public void Collect(List<ExportScopeItem> into)
    {
        if (IsChecked == true) into.Add(new ExportScopeItem(Node.Group, Node.Path));
        else if (IsChecked is null) foreach (var c in Children) c.Collect(into);
    }

    /// <summary>Keys of the unticked nodes ("GROUP/a/b"), to keep the choice when the tree is rebuilt.</summary>
    public IEnumerable<string> Unticked()
    {
        if (IsChecked == false) { yield return Key; yield break; }
        foreach (var c in Children)
            foreach (var k in c.Unticked()) yield return k;
    }

    public string Key => new ExportScopeItem(Node.Group, Node.Path).ToString();

    /// <summary>Unticks the nodes whose key is in <paramref name="keys"/> (after a rebuild).</summary>
    public void Restore(IReadOnlySet<string> keys)
    {
        if (keys.Contains(Key)) { IsChecked = false; return; }
        foreach (var c in Children) c.Restore(keys);
    }
}
