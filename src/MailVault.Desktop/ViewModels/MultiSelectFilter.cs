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
/// filter, and the checked values. Nothing checked means "all". <see cref="Changed"/> fires when the selection changes.
/// </summary>
public sealed partial class MultiSelectFilter : ObservableObject
{
    private bool _silent;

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

    /// <summary>The selection changed (each click).</summary>
    public event Action? Changed;

    /// <summary>The drop-down closed after its selection changed: the moment to re-run a query.</summary>
    public event Action? Committed;

    private bool _dirty;

    partial void OnIsOpenChanged(bool value)
    {
        if (value || !_dirty) return;
        _dirty = false;
        Committed?.Invoke();
    }

    public IReadOnlyList<string> SelectedValues => Options.Where(o => o.IsChecked && !o.IsUnlabeled).Select(o => o.Value).ToList();
    public bool UnlabeledSelected => Options.Any(o => o.IsChecked && o.IsUnlabeled);
    public bool HasSelection => Options.Any(o => o.IsChecked);

    /// <summary>"All", the one value checked, or "N selected".</summary>
    public string Summary
    {
        get
        {
            var on = Options.Where(o => o.IsChecked).ToList();
            return on.Count switch { 0 => Loc.T("Filter.All"), 1 => on[0].Label, _ => Loc.F("Filter.Selected", on.Count) };
        }
    }

    partial void OnSearchChanged(string value) => View.Refresh();

    /// <summary>Replaces the choices with <paramref name="labels"/>, keeping what was checked when it still exists.</summary>
    public void Load(IEnumerable<LabelCount> labels)
    {
        var keep = Options.Where(o => o.IsChecked).Select(o => o.Value).ToHashSet();
        _silent = true;
        foreach (var o in Options) o.PropertyChanged -= OnOptionChanged;
        Options.Clear();
        // The "not labelled yet" entry always comes first.
        foreach (var l in labels.OrderBy(l => l.Name.Length == 0 ? 0 : 1).ThenBy(l => l.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var o = new FilterOption
            {
                Value = l.Name, Count = l.Threads, IsChecked = keep.Contains(l.Name),
                Label = l.Name.Length == 0 ? Loc.T("Filter.Unlabeled") : l.Name,
            };
            o.PropertyChanged += OnOptionChanged;
            Options.Add(o);
        }
        _silent = false;
        Notify();
    }

    [RelayCommand]
    private void ClearAll()
    {
        if (!HasSelection) return;
        _silent = true;
        foreach (var o in Options) o.IsChecked = false;
        _silent = false;
        Raise();
    }

    private void OnOptionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(FilterOption.IsChecked) || _silent) return;
        Raise();
    }

    private void Raise()
    {
        Notify();
        Changed?.Invoke();
        if (IsOpen) _dirty = true;
        else Committed?.Invoke();
    }

    private void Notify()
    {
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(HasSelection));
    }
}
