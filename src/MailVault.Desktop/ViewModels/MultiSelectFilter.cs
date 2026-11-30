using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailVault.Core.Data;
using MailVault.Desktop.Services;

namespace MailVault.Desktop.ViewModels;

/// <summary>One choice of a <see cref="MultiSelectFilter"/>: a label value in use ("" = not labelled yet) and its thread count.</summary>
public sealed partial class FilterOption : ObservableObject
{
    public required string Value { get; init; }
    public required string Label { get; init; }
    public int Count { get; init; }
    public bool IsUnlabeled => Value.Length == 0;
    [ObservableProperty] public partial bool IsChecked { get; set; }
}

/// <summary>
/// State of a multi-select drop-down (client, project, internal topic…): the labels in use with their counts, a quick text
/// filter, the boxes ticked in the open drop-down, and the selection in effect. Ticking only changes the drop-down; the
/// selection takes effect when the user clicks Apply (<see cref="Committed"/>). Closing without Apply puts the ticks back.
/// Nothing applied means "all". A disabled filter (it means nothing for the chosen group) selects nothing.
/// </summary>
public sealed partial class MultiSelectFilter : ObservableObject
{
    private HashSet<string> _applied = [];

    public MultiSelectFilter(string hintKey)
    {
        HintKey = hintKey;
        View = CollectionViewSource.GetDefaultView(Options);
        View.Filter = o => string.IsNullOrWhiteSpace(Search) || o is FilterOption f
            && (f.IsUnlabeled || f.Label.Contains(Search.Trim(), StringComparison.CurrentCultureIgnoreCase));
    }

    public string HintKey { get; }
    public string Hint => Loc.T(HintKey);
    public ObservableCollection<FilterOption> Options { get; } = [];
    public ICollectionView View { get; }
    [ObservableProperty] public partial string Search { get; set; } = "";
    [ObservableProperty] public partial bool IsOpen { get; set; }

    /// <summary>False when the filter means nothing for the chosen group: shown greyed out and not applied.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Summary))] public partial bool IsEnabled { get; set; } = true;

    /// <summary>The selection in effect changed (Apply, Clear, or choices that disappeared).</summary>
    public event Action? Changed;

    /// <summary>The user applied a new selection: the moment to re-run a query.</summary>
    public event Action? Committed;

    partial void OnIsOpenChanged(bool value)
    {
        if (value) { Search = ""; return; }
        // Closed without Apply: the ticks go back to the selection in effect.
        foreach (var o in Options) o.IsChecked = _applied.Contains(o.Value);
    }

    partial void OnIsEnabledChanged(bool value)
    {
        if (!value) IsOpen = false;
    }

    public IReadOnlyList<string> SelectedValues => IsEnabled ? Options.Where(o => !o.IsUnlabeled && _applied.Contains(o.Value)).Select(o => o.Value).ToList() : [];
    public bool UnlabeledSelected => IsEnabled && _applied.Contains("");
    public bool HasSelection => _applied.Count > 0;

    /// <summary>Applied values including "" for "not labelled yet" (empty when disabled).</summary>
    public IReadOnlyCollection<string> AppliedValues => IsEnabled ? _applied : [];

    /// <summary>"All", the one value applied, or "N selected".</summary>
    public string Summary
    {
        get
        {
            if (!IsEnabled) return Loc.T("Filter.NotApplicable");
            var on = Options.Where(o => _applied.Contains(o.Value)).ToList();
            return on.Count switch { 0 => Loc.T("Filter.All"), 1 => on[0].Label, _ => Loc.F("Filter.Selected", on.Count) };
        }
    }

    partial void OnSearchChanged(string value) => View.Refresh();

    /// <summary>
    /// Replaces the choices with <paramref name="labels"/>. Applied values that no longer exist are dropped; returns true
    /// when that changed the selection in effect (the caller's query must then run again).
    /// </summary>
    public bool Load(IEnumerable<LabelCount> labels)
    {
        var list = labels.ToList();
        var names = list.Select(l => l.Name).ToHashSet(StringComparer.Ordinal);
        var before = _applied.Count;
        _applied.RemoveWhere(v => !names.Contains(v));
        var pruned = _applied.Count != before;
        Options.Clear();
        // The "not labelled yet" entry always comes first.
        foreach (var l in list.OrderBy(l => l.Name.Length == 0 ? 0 : 1).ThenBy(l => l.Name, StringComparer.CurrentCultureIgnoreCase))
            Options.Add(new FilterOption
            {
                Value = l.Name, Count = l.Threads, IsChecked = _applied.Contains(l.Name),
                Label = l.Name.Length == 0 ? Loc.T("Filter.Unlabeled") : l.Name,
            });
        Notify();
        if (pruned) Changed?.Invoke();
        return pruned;
    }

    /// <summary>The ticked boxes become the selection in effect.</summary>
    [RelayCommand]
    private void Apply()
    {
        var ticked = Options.Where(o => o.IsChecked).Select(o => o.Value).ToHashSet(StringComparer.Ordinal);
        var changed = !ticked.SetEquals(_applied);
        _applied = ticked;
        IsOpen = false;
        if (!changed) return;
        Notify();
        Changed?.Invoke();
        Committed?.Invoke();
    }

    /// <summary>Clears the selection and applies at once ("all").</summary>
    [RelayCommand]
    private void ClearAll()
    {
        foreach (var o in Options) o.IsChecked = false;
        Apply();
    }

    private void Notify()
    {
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(HasSelection));
    }
}
