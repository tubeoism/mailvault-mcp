using System.Globalization;
using System.Windows;
using MailVault.Core.Data;
using MailVault.Core.Domain;
using MailVault.Core.Export;
using MailVault.Desktop.Converters;
using MailVault.Desktop.Services;
using MailVault.Desktop.ViewModels;

namespace MailVault.Desktop.Tests;

public class ConverterTests
{
    private static object Convert(System.Windows.Data.IValueConverter c, object? value, object? parameter = null) =>
        c.Convert(value!, typeof(object), parameter!, CultureInfo.InvariantCulture);

    [Fact]
    public void Booleans()
    {
        var inverse = new InverseBoolConverter();
        Assert.Equal((false, true, true), (Convert(inverse, true), Convert(inverse, false), Convert(inverse, null)));
        Assert.Equal(false, inverse.ConvertBack(true, typeof(bool), null!, CultureInfo.InvariantCulture));
        Assert.Equal(Visibility.Collapsed, Convert(new InverseBoolToVisibilityConverter(), true));
        Assert.Equal(Visibility.Visible, Convert(new InverseBoolToVisibilityConverter(), false));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("a", false)]
    [InlineData(5, false)]
    public void Empty_values(object? value, bool empty)
    {
        var c = new NullOrEmptyToVisibilityConverter();
        Assert.Equal(empty ? Visibility.Visible : Visibility.Collapsed, Convert(c, value));
        Assert.Equal(empty ? Visibility.Collapsed : Visibility.Visible, Convert(c, value, "Invert"));
        Assert.Equal(Visibility.Visible, Convert(c, new List<int>()));
    }

    [Fact]
    public void Numbers()
    {
        var zero = new ZeroToVisibilityConverter();
        Assert.Equal((Visibility.Visible, Visibility.Collapsed, Visibility.Visible), (Convert(zero, 0L), Convert(zero, 3), Convert(zero, 3, "Invert")));
        var index = new IndexToVisibilityConverter();
        Assert.Equal((Visibility.Visible, Visibility.Collapsed, Visibility.Collapsed), (Convert(index, 2, "2"), Convert(index, 1, "2"), Convert(index, 2, "x")));
    }

    [Fact]
    public void Scores_and_groups() => Sta.Run(() =>
    {
        var score = new ScoreToBrushConverter();
        object[] expected = [ScoreBrushes.None, ScoreBrushes.Low, ScoreBrushes.Low, ScoreBrushes.Mid, ScoreBrushes.High, ScoreBrushes.High];
        for (var i = 0; i <= 5; i++) Assert.Same(expected[i], Convert(score, i));
        Assert.Same(ScoreBrushes.None, Convert(score, null));
        var group = new GroupToTextConverter();
        Assert.Equal(4, Enum.GetValues<ThreadGroup>().Select(g => Convert(group, g)).Distinct().Count());
        Assert.Equal(Loc.T("Group.Client"), Convert(group, ThreadGroup.Client));
        Assert.Equal("", Convert(group, null));
    });
}

public class ExportTreeItemTests
{
    private static ExportTreeNode Node(int threads, string[] path, params ExportTreeNode[] children) =>
        new(ThreadGroup.Client, path, path.Length == 0 ? "" : path[^1], threads, children);

    private static ExportTreeItem Tree() => new(Node(6, [],
        Node(4, ["Delta"], Node(3, ["Delta", "Chung"]), Node(1, ["Delta", "Kiểm toán 2024"])),
        Node(2, ["ABC"], Node(2, ["ABC", "Chung"]))), null);

    private static string[] Collected(ExportTreeItem root)
    {
        var list = new List<ExportScopeItem>();
        root.Collect(list);
        return [.. list.Select(i => i.ToString())];
    }

    [Fact]
    public void Ticks_go_down_and_the_state_goes_up()
    {
        var root = Tree();
        var changes = 0;
        root.Changed += () => changes++;
        var (delta, abc) = (root.Children[0], root.Children[1]);
        Assert.Equal(["CLIENT"], Collected(root));

        delta.Children[1].IsChecked = false;
        Assert.Equal((null, null, true, 1), (root.IsChecked, delta.IsChecked, abc.IsChecked, changes));
        Assert.Equal(["CLIENT/Delta/Chung", "CLIENT/ABC"], Collected(root));

        delta.IsChecked = false;
        Assert.All(delta.Children, c => Assert.False(c.IsChecked));
        delta.IsChecked = null;                                                 // a click on a "partly" box
        Assert.True(root.IsChecked);

        root.IsChecked = false;
        Assert.Empty(Collected(root));
        Assert.All(root.Children, c => Assert.False(c.IsChecked));
    }

    [Fact]
    public void The_choice_is_restored_on_a_rebuilt_tree()
    {
        var root = Tree();
        root.Children[0].Children[1].IsChecked = false;
        root.Children[1].IsChecked = false;
        var keys = root.Unticked().ToHashSet();
        Assert.Equal(["CLIENT/ABC", "CLIENT/Delta/Kiểm toán 2024"], keys.Order(StringComparer.Ordinal));

        var again = Tree();
        again.Restore(keys);
        Assert.Equal(Collected(root), Collected(again));
        Assert.Null(again.IsChecked);
    }
}

/// <summary>Closing the drop-down applies the ticks at once, so these need no running dispatcher.</summary>
public class LabelFilterTests
{
    private static LabelCount L(string name, int threads) => new() { Name = name, Threads = threads };

    private static void Tick(MultiSelectFilter f, params string[] values)
    {
        f.IsOpen = true;
        foreach (var o in f.Options.Where(o => values.Contains(o.Value))) f.Pick(o);
        f.IsOpen = false;
    }

    [Fact]
    public void Ticks_make_one_selection_and_vanished_values_are_dropped() => Sta.Run(() =>
    {
        var f = new MultiSelectFilter("Search.Clients");
        var committed = 0;
        f.Committed += () => committed++;
        Assert.False(f.Load([L("Delta", 2), L("ABC", 1), L("", 4)]));
        Assert.Equal(["", "ABC", "Delta"], f.Options.Select(o => o.Value));     // "not labelled yet" first
        Assert.Equal(Loc.T("Filter.All"), f.Summary);
        Assert.True(f.Entries[0].IsSummary && f.Entries[^1].IsClear);

        Tick(f, "Delta");
        Assert.Equal(("Delta", 1), (f.Summary, committed));
        Tick(f, "", "ABC");
        Assert.Equal(["ABC", "Delta"], f.SelectedValues);
        Assert.True(f.UnlabeledSelected);
        Assert.Equal(Loc.F("Filter.Selected", 3), f.SummaryEntry.Text);

        var option = f.Options[1];
        Assert.False(f.Load([L("", 4), L("ABC", 9), L("Delta", 2)]));           // same choices: updated in place
        Assert.Same(option, f.Options[1]);
        Assert.Equal(9, option.Count);

        Assert.True(f.Load([L("ABC", 1)]));
        Assert.Equal(["ABC"], f.SelectedValues);
        Assert.False(f.UnlabeledSelected);
        f.IsEnabled = false;
        Assert.Empty(f.SelectedValues);
        Assert.Equal(Loc.T("Filter.NotApplicable"), f.Summary);
        f.IsEnabled = true;
        f.Pick(f.Entries[^1]);
        Assert.False(f.HasSelection);
        Assert.Equal(3, committed);
    });

    [Fact]
    public void Projects_follow_the_chosen_client_and_the_group() => Sta.Run(() =>
    {
        var f = new DependentLabelFilters();
        ThreadLabelCombo C(ThreadGroup g, string client, string project, string topic) => new() { Group = g, Client = client, Project = project, Topic = topic, Threads = 1 };
        f.SetIndex(new ThreadLabelIndex(
        [
            C(ThreadGroup.Client, "Delta", "Kiểm toán 2024", ""), C(ThreadGroup.Client, "ABC", "Thuế 2024", ""),
            C(ThreadGroup.Internal, "", "", "Nhân sự"),
        ]));
        Assert.Equal(["", "Kiểm toán 2024", "Thuế 2024"], f.Project.Options.Select(o => o.Value));

        Tick(f.Project, "Thuế 2024");
        Tick(f.Client, "Delta");
        Assert.Equal(["Kiểm toán 2024"], f.Project.Options.Select(o => o.Value));
        Assert.Empty(f.Project.SelectedValues);                                 // not a project of Delta

        f.Client.IsOpen = true;
        f.Project.IsOpen = true;
        Assert.False(f.Client.IsOpen);

        Assert.True(f.SetGroup(ThreadGroup.Internal));
        Assert.Equal((false, false, true), (f.Client.IsEnabled, f.Project.IsEnabled, f.Topic.IsEnabled));
        f.SetGroup(ThreadGroup.Client);
        Assert.Equal((true, false), (f.Client.IsEnabled, f.Topic.IsEnabled));
    });
}
