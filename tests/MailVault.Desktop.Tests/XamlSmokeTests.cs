using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MailVault.Core;
using MailVault.Core.Domain;
using MailVault.Desktop.Services;
using MailVault.Desktop.Views;
using ThemeMode = MailVault.Desktop.Services.ThemeMode;

namespace MailVault.Desktop.Tests;

/// <summary>
/// XAML is only parsed when a view is created: a wrong resource key, binding converter or attached property compiles and
/// then fails for the user. Every view, control and window the app can create without arguments is built here, in both
/// themes, so such errors fail the build instead.
/// </summary>
public sealed class XamlSmokeTests
{
    /// <summary>UserControls and Windows of the desktop assembly that have a public parameterless constructor.</summary>
    public static TheoryData<string> Views()
    {
        var data = new TheoryData<string>();
        foreach (var t in typeof(App).Assembly.GetTypes()
                     .Where(t => !t.IsAbstract && (typeof(UserControl).IsAssignableFrom(t) || typeof(Window).IsAssignableFrom(t))
                                 && t.GetConstructor(Type.EmptyTypes) is not null)
                     .OrderBy(t => t.FullName, StringComparer.Ordinal))
            data.Add(t.FullName!);
        return data;
    }

    [Theory]
    [MemberData(nameof(Views))]
    public void View_loads_in_both_themes(string typeName) => Sta.Run(() =>
    {
        var type = typeof(App).Assembly.GetType(typeName, throwOnError: true)!;
        var theme = new ThemeService();
        try
        {
            foreach (var mode in new[] { ThemeMode.Light, ThemeMode.Dark })
            {
                theme.Apply(mode);
                var element = (FrameworkElement)Activator.CreateInstance(type)!;
                if (element is Window w) w.Close();
                else element.Measure(new Size(1200, 800));
            }
        }
        finally
        {
            theme.Apply(ThemeMode.Light);
            theme.Dispose();
        }
    });

    /// <summary>The windows that need arguments (sample data only), by name.</summary>
    private static readonly Dictionary<string, Func<Window>> WithArguments = new()
    {
        ["Choice"] = () => new ChoiceWindow("Xuất", "Chọn định dạng", "Tiếp tục", [("PST", "Mở bằng Outlook"), ("mbox", "Mở bằng Thunderbird")]),
        ["ManualGroup"] = () => new ManualGroupWindow(
            new ThreadRecord { Subject = "Hợp đồng dịch vụ", Group = ThreadGroup.Project, ProjectName = "Delta DD" }, ["ABC"], ["Delta DD"], ["Nhân sự"]),
        ["NewHold"] = () => new NewHoldWindow(),
        ["WorkspaceMove"] = () => new WorkspaceMoveWindow(new Workspace(Path.Combine(Path.GetTempPath(), "mv-a")), @"D:\Vault", [], []),
        ["Welcome"] = () => new WelcomeWindow(Path.Combine(Path.GetTempPath(), "mv-none")),
        ["WelcomeAgain"] = () => new WelcomeWindow(Path.Combine(Path.GetTempPath(), "mv-none"), again: true),
        ["Splash"] = () => new SplashWindow("Đang mở kho…"),
    };

    public static TheoryData<string> Dialogs() => [.. WithArguments.Keys];

    [Theory]
    [MemberData(nameof(Dialogs))]
    public void Dialog_loads_in_both_themes_with_the_app_font(string name) => Sta.Run(() =>
    {
        var theme = new ThemeService();
        try
        {
            foreach (var mode in new[] { ThemeMode.Light, ThemeMode.Dark })
            {
                theme.Apply(mode);
                var w = WithArguments[name]();
                ((FrameworkElement)w.Content).Measure(new Size(700, 900));
                if (name != "Splash") Assert.Contains("Roboto", w.FontFamily.Source);   // Splash is drawn before the fonts load
                w.Close();
            }
        }
        finally
        {
            theme.Apply(ThemeMode.Light);
            theme.Dispose();
        }
    });

    [Fact]
    public void Dialogs_start_from_what_they_were_given() => Sta.Run(() =>
    {
        var choice = (ChoiceWindow)WithArguments["Choice"]();
        Assert.Equal(0, choice.Chosen);
        choice.Close();
        var group = (ManualGroupWindow)WithArguments["ManualGroup"]();
        Assert.Equal((ThreadGroup.Project, "Delta DD", null), (group.Group, group.EntityName, group.Note));
        group.Close();
    });

    [Fact]
    public void There_are_views_to_check() => Assert.True(((IEnumerable<object[]>)Views()).Count() >= 10);

    [Fact]
    public void Button_with_icon_and_text_is_named_by_its_text() => Sta.Run(() =>
    {
        var panel = new StackPanel();
        panel.Children.Add(new MaterialDesignThemes.Wpf.PackIcon());
        panel.Children.Add(new TextBlock { Text = " Quét " });
        var inner = new StackPanel();
        inner.Children.Add(new TextBlock { Text = "lại" });
        panel.Children.Add(inner);
        Assert.Equal("Quét lại", AccessibleNames.NameOf(panel));
    });

    [Fact]
    public void Shared_button_styles_name_buttons_from_their_content() => Sta.Run(() =>
    {
        foreach (var key in new[] { "PrimaryButton", "SecondaryButton", "TextButton" })
        {
            var style = (Style)Application.Current.FindResource(key);
            var button = new Button { Style = style };
            Assert.True(AccessibleNames.GetFromContent(button), key);
        }
    });

    [Fact]
    public void Explicit_names_are_kept() => Sta.Run(() =>
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = "Text" });
        var button = new Button { Content = panel };
        AutomationProperties.SetName(button, "Explicit");
        AccessibleNames.SetFromContent(button, true);
        button.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent, button));
        Assert.Equal("Explicit", AutomationProperties.GetName(button));
    });
}
