using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailVault.Core.Data;
using MailVault.Desktop.Services;

namespace MailVault.Desktop.ViewModels;

/// <summary>An entry of the filter's ComboBox: the summary shown in the closed box, a choice, or the "clear" action.</summary>
public abstract class FilterEntry : ObservableObject
{
    public virtual bool IsSummary => false;
    public virtual bool IsClear => false;
    /// <summary>Text used by the ComboBox's type-ahead (TextSearch).</summary>
    public abstract string SearchText { get; }
}

/// <summary>Hidden first entry, always selected: the closed ComboBox shows it ("All", one name, or "N selected").</summary>
public sealed class FilterSummary : FilterEntry
{
    private string _text = "";
    public string Text
    {
        get => _text;
        set { if (SetProperty(ref _text, value)) OnPropertyChanged(nameof(SearchText)); }
    }
    public override bool IsSummary => true;
    /// <summary>
    /// The ComboBox's Text comes from the selected entry's SearchText; Material Design floats the hint (the label on the
    /// outline) only when that Text is not empty, so the summary must expose what it shows.
    /// </summary>
    public override string SearchText => Text;
}

/// <summary>Last entry: clears the selection.</summary>
public sealed class FilterClear : FilterEntry
{
    public string Text => Loc.T("Filter.Clear");
    public override bool IsClear => true;
    public override string SearchText => Text;
}

/// <summary>One choice of a <see cref="MultiSelectFilter"/>: a label value in use ("" = not labelled yet) and its thread count.</summary>
public sealed partial class FilterOption : FilterEntry
{
    public override string SearchText => Label;
    public required string Value { get; init; }
    public required string Label { get; init; }
    [ObservableProperty] public partial int Count { get; set; }
    public bool IsUnlabeled => Value.Length == 0;
    [ObservableProperty] public partial bool IsChecked { get; set; }
}

/// <summary>
/// State of a multi-select drop-down (client, project, internal topic…): the labels in use with their counts, a quick text
/// filter and the selection in effect. Like a ComboBox, a tick takes effect by itself: ticks made in quick succession are
/// applied together a moment later (<see cref="Committed"/>), and the list stays open to tick more. Nothing ticked means
/// "all". A disabled filter (it means nothing for the chosen group) selects nothing.
/// </summary>
public sealed partial class MultiSelectFilter : ObservableObject
{
    private HashSet<string> _applied = [];
    private bool _syncing;
    private System.Windows.Threading.DispatcherTimer? _pending;

    /// <summary>How long ticks are gathered before the list is filtered (one query for several quick ticks).</summary>
    public static readonly TimeSpan CommitDelay = TimeSpan.FromMilliseconds(250);

    public MultiSelectFilter(string hintKey)
    {
        HintKey = hintKey;
        Entries.Add(SummaryEntry);
        Entries.Add(_clear);
        SummaryEntry.Text = Summary;
    }

    public string HintKey { get; }
    public string Hint => Loc.T(HintKey);
    public ObservableCollection<FilterOption> Options { get; } = [];

    /// <summary>What the ComboBox lists: the hidden summary, the choices, then "clear".</summary>
    public ObservableCollection<FilterEntry> Entries { get; } = [];
    public FilterSummary SummaryEntry { get; } = new();
    private readonly FilterClear _clear = new();
    [ObservableProperty] public partial bool IsOpen { get; set; }

    /// <summary>False when the filter means nothing for the chosen group: shown greyed out and not applied.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Summary))] public partial bool IsEnabled { get; set; } = true;

    /// <summary>The selection in effect changed (Apply, Clear, or choices that disappeared).</summary>
    public event Action? Changed;

    /// <summary>The user applied a new selection: the moment to re-run a query.</summary>
    public event Action? Committed;

    partial void OnIsOpenChanged(bool value)
    {
        if (value) return;
        CommitNow();   // ticks still waiting take effect when the list closes
    }

    partial void OnIsEnabledChanged(bool value)
    {
        if (!value) IsOpen = false;
        SummaryEntry.Text = Summary;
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

    /// <summary>
    /// Replaces the choices with <paramref name="labels"/>. Applied values that no longer exist are dropped; returns true
    /// when that changed the selection in effect (the caller's query must then run again).
    /// </summary>
    public bool Load(IEnumerable<LabelCount> labels)
    {
        // The "not labelled yet" entry always comes first.
        var list = labels.OrderBy(l => l.Name.Length == 0 ? 0 : 1).ThenBy(l => l.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        var names = list.Select(l => l.Name).ToHashSet(StringComparer.Ordinal);
        var before = _applied.Count;
        _applied.RemoveWhere(v => !names.Contains(v));
        var pruned = _applied.Count != before;
        _syncing = true;
        try
        {
            if (list.Select(l => l.Name).SequenceEqual(Options.Select(o => o.Value), StringComparer.Ordinal))
            {
                // Same choices (the usual case after a reload): update in place, so an open list does not flicker, lose
                // its scroll position or the box under the mouse.
                for (var i = 0; i < list.Count; i++)
                {
                    Options[i].Count = list[i].Threads;
                    Options[i].IsChecked = _applied.Contains(list[i].Name);
                }
            }
            else
            {
                foreach (var o in Options) o.PropertyChanged -= OnOptionChanged;
                Options.Clear();
                while (Entries.Count > 2) Entries.RemoveAt(1);
                foreach (var l in list)
                {
                    var o = new FilterOption
                    {
                        Value = l.Name, Count = l.Threads, IsChecked = _applied.Contains(l.Name),
                        Label = l.Name.Length == 0 ? Loc.T("Filter.Unlabeled") : l.Name,
                    };
                    o.PropertyChanged += OnOptionChanged;
                    Options.Add(o);
                    Entries.Insert(Entries.Count - 1, o);
                }
            }
        }
        finally { _syncing = false; }
        Notify();
        if (pruned) Changed?.Invoke();
        return pruned;
    }

    /// <summary>A box ticked or unticked by the user: filter shortly (several quick ticks make one query).</summary>
    private void OnOptionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_syncing || e.PropertyName != nameof(FilterOption.IsChecked)) return;
        if (_pending is null)
        {
            _pending = new System.Windows.Threading.DispatcherTimer { Interval = CommitDelay };
            _pending.Tick += (_, _) => CommitNow();
        }
        _pending.Stop();
        _pending.Start();
    }

    /// <summary>The ticked boxes become the selection in effect (and the query runs) if they differ from it.</summary>
    private void CommitNow()
    {
        _pending?.Stop();
        var ticked = Options.Where(o => o.IsChecked).Select(o => o.Value).ToHashSet(StringComparer.Ordinal);
        if (ticked.SetEquals(_applied)) return;
        _applied = ticked;
        Notify();
        Changed?.Invoke();
        Committed?.Invoke();
    }

    /// <summary>Clears the selection and filters at once ("all").</summary>
    [RelayCommand]
    private void ClearAll()
    {
        _syncing = true;
        try { foreach (var o in Options) o.IsChecked = false; }
        finally { _syncing = false; }
        CommitNow();
    }

    /// <summary>The user picked <paramref name="entry"/> in the list (a click beside its box, or Enter): tick or clear.</summary>
    public void Pick(FilterEntry? entry)
    {
        if (entry is FilterOption o) o.IsChecked = !o.IsChecked;
        else if (entry is FilterClear) ClearAll();
    }

    private void Notify()
    {
        SummaryEntry.Text = Summary;
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(HasSelection));
    }
}
