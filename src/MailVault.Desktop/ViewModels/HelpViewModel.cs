using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailVault.Desktop.Services;

namespace MailVault.Desktop.ViewModels;

public sealed record HelpTopic(string Id)
{
    public string Title => Loc.T($"Help.{Id}.Title");
    public string Body => Loc.T($"Help.{Id}.Body");
}

/// <summary>
/// The help panel on the right: one topic at a time, or the list of all topics. Texts live in the string resources
/// (<c>Help.&lt;id&gt;.Title</c> / <c>.Body</c>), in both languages.
/// </summary>
public sealed partial class HelpViewModel : ObservableObject
{
    /// <summary>All topics, in the order of the app's workflow.</summary>
    public IReadOnlyList<HelpTopic> Topics { get; } =
    [
        new("Start"), new("Overview"), new("Sources"), new("Rules"), new("ManualGroup"), new("Ai"), new("Review"), new("Insight"),
        new("Criteria"), new("Export"), new("Search"), new("Profiles"), new("Evidence"), new("Workspace"), new("Keep"), new("Retention"),
        new("Connect"), new("Advanced"), new("ServiceLines"), new("Update"), new("Tray"),
    ];

    [ObservableProperty] public partial bool IsOpen { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowingTopic), nameof(ShowingIndex))] public partial HelpTopic? Current { get; set; }

    public bool ShowingTopic => Current is not null;
    public bool ShowingIndex => Current is null;

    public void Show(string? topic)
    {
        Current = Topics.FirstOrDefault(t => t.Id == topic);
        IsOpen = true;
    }

    [RelayCommand]
    private void ShowIndex()
    {
        Current = null;
        IsOpen = true;
    }

    [RelayCommand]
    private void Open(HelpTopic? topic)
    {
        Current = topic;
        IsOpen = true;
    }

    [RelayCommand]
    private void Close() => IsOpen = false;
}
