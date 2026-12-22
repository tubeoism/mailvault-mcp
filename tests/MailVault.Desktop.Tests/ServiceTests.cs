using System.Windows.Controls;
using System.Windows.Documents;
using CommunityToolkit.Mvvm.Input;
using Dapper;
using MailVault.Desktop.Controls;
using MailVault.Desktop.Services;
using MailVault.Tests;
using ThemeMode = MailVault.Desktop.Services.ThemeMode;

namespace MailVault.Desktop.Tests;

public class UiTaskTests
{
    [Fact]
    public Task Only_the_latest_load_is_shown_and_a_replaced_one_is_cancelled() => UiSession.RunAsync(async () =>
    {
        foreach (var cancel in new[] { false, true })
        {
            var loader = new BackgroundLoader(cancelPrevious: cancel);
            var shown = new List<string>();
            using var gate = new ManualResetEventSlim();
            var first = loader.RunAsync("test", () => { gate.Wait(); return "first"; }, shown.Add);
            var second = loader.RunAsync("test", () => "second", shown.Add);
            await second;
            Assert.True(loader.IsBusy);
            gate.Set();
            await first;
            Assert.Equal(["second"], shown);
            Assert.False(loader.IsBusy);

            loader.Invalidate();                                                // nothing running: its source is already released
            await loader.RunAsync("test", () => "third", shown.Add);
            Assert.Equal(["second", "third"], shown);
        }
    });

    [Fact]
    public Task An_error_reaches_the_caller_and_ends_the_busy_state() => UiSession.RunAsync(async () =>
    {
        var loader = new BackgroundLoader();
        await Assert.ThrowsAsync<FormatException>(() => loader.RunAsync<int>("test", () => throw new FormatException(), _ => { }));
        Assert.False(loader.IsBusy);
    });

    [Fact]
    public Task A_write_on_a_locked_database_says_so_and_saves_nothing() => UiSession.RunAsync(async () =>
    {
        using var ws = new TempWorkspace();
        var ui = new FakeDialogs();
        var wait = UiTask.UserWriteWait;
        using var other = ws.Repo.Db.Open();
        using var tx = other.BeginTransaction(deferred: false);
        other.Execute("INSERT INTO settings(key, value) VALUES('test.lock','1')", transaction: tx);
        try
        {
            UiTask.UserWriteWait = TimeSpan.FromMilliseconds(200);
            Assert.False(await UiTask.TryWriteAsync(ui, "t", ws.Workspace, "test", () => ws.Repo.SetSetting("firm.name", "Acme")));
        }
        finally { UiTask.UserWriteWait = wait; }
        Assert.Equal(Loc.T("Common.DbBusy"), Assert.Single(ui.Errors));
        tx.Rollback();
        Assert.True(await UiTask.TryWriteAsync(ui, "t", ws.Workspace, "test", () => ws.Repo.SetSetting("firm.name", "Acme")));
        Assert.Equal("Acme", ws.Repo.GetSetting("firm.name"));
    });
}

/// <summary>settings.json in the redirected folder (<see cref="TestSettings"/>).</summary>
public class AppSettingsTests
{
    private static string File => Path.Combine(TestSettings.Folder, "settings.json");

    [Fact]
    public void Settings_come_back_as_saved()
    {
        if (System.IO.File.Exists(File)) System.IO.File.Delete(File);
        var first = AppSettings.Load();
        Assert.True(first.IsFirstRun);
        first.WorkspaceFolder = @"D:\Vault";
        first.Theme = ThemeMode.Dark;
        first.UpdateChannel = UpdateChannel.Beta;
        first.Save();
        Assert.False(first.IsFirstRun);
        Assert.DoesNotContain("DownloadedUpdate", System.IO.File.ReadAllText(File));   // only written once there is a package

        var again = AppSettings.Load();
        Assert.Equal((@"D:\Vault", ThemeMode.Dark, UpdateChannel.Beta, false), (again.WorkspaceFolder, again.Theme, again.UpdateChannel, again.IsFirstRun));
        (again.DownloadedUpdateVersion, again.DownloadedUpdateChannel) = ("1.2.0", UpdateChannel.Beta);
        again.Save();
        again = AppSettings.Load();
        Assert.True(UpdateRules.IsFromChannel("1.2.0", again.DownloadedUpdateVersion, again.DownloadedUpdateChannel, again.UpdateChannel));


        // Damaged: the user is asked for the folder again, and the damaged file is kept when the settings are saved.
        System.IO.File.WriteAllText(File, "{ broken");
        var damaged = AppSettings.Load();
        Assert.Equal((false, true, true, null), (damaged.IsFirstRun, damaged.WorkspaceLost, damaged.WasDamaged, damaged.CannotOpen));
        damaged.WorkspaceFolder = @"D:\Vault";
        damaged.Save();
        Assert.Equal("{ broken", System.IO.File.ReadAllText(Assert.Single(Directory.GetFiles(TestSettings.Folder, "settings.damaged-*.json"))));
        Assert.Equal((@"D:\Vault", false, false), (AppSettings.Load().WorkspaceFolder, damaged.WorkspaceLost, damaged.WasDamaged));

        // One bad value costs only itself.
        System.IO.File.WriteAllText(File, """{ "WorkspaceFolder": "D:\\Vault", "Theme": "Dark", "Language": "en", "MinimizeToTray": true }""");
        var partly = AppSettings.Load();
        Assert.Equal((false, true), (partly.WorkspaceLost, partly.WasDamaged));
        Assert.Equal((@"D:\Vault", ThemeMode.System, "en", true), (partly.WorkspaceFolder, partly.Theme, partly.Language, partly.MinimizeToTray));

        System.IO.File.WriteAllText(File, """{ "WorkspaceFolder": null, "Language": "en" }""");
        Assert.True(AppSettings.Load().WorkspaceLost);

        // Held by another program: not damaged, so nothing may be written over it.
        using (System.IO.File.Open(File, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.NotNull(AppSettings.Load().CannotOpen);
        Assert.Null(AppSettings.Load().CannotOpen);
    }

    [Fact]
    public void The_last_workspace_is_suggested_only_while_it_holds_a_database()
    {
        var folder = Directory.CreateTempSubdirectory("mv-last").FullName;
        try
        {
            Assert.Null(OverviewSnapshot.LastWorkspace(folder));
            new OverviewSnapshot(folder, new Core.Data.PipelineStats(), [], null, false).Write(folder);
            Assert.Null(OverviewSnapshot.LastWorkspace(folder));
            System.IO.File.WriteAllText(Path.Combine(folder, Core.Data.StateDatabase.FileName), "");
            Assert.Equal(folder, OverviewSnapshot.LastWorkspace(folder));
        }
        finally { Directory.Delete(folder, true); }
    }
}

public class TextControlTests
{
    [Fact]
    public void Matched_words_are_highlighted() => Sta.Run(() =>
    {
        string[] Runs(string? text)
        {
            var tb = new TextBlock();
            Highlight.SetText(tb, text);
            return [.. tb.Inlines.OfType<Run>().Select(r => (r.FontWeight == System.Windows.FontWeights.SemiBold ? "*" : "") + r.Text)];
        }
        Assert.Equal(["hồ sơ ", "*thuế", " năm ", "*2024"], Runs("hồ sơ [thuế] năm [2024]"));
        Assert.Equal(["thiếu ngoặc [thuế"], Runs("thiếu ngoặc [thuế"));
        Assert.Empty(Runs(null));
    });

    [Fact]
    public void Markdown_shows_tables_and_citation_links() => Sta.Run(() =>
    {
        var opened = new List<string?>();
        var view = new MarkdownView
        {
            CitationCommand = new RelayCommand<string>(opened.Add),
            Markdown = "# Hồ sơ\n\nĐã ký **hợp đồng [E1, E2/T4]** và [T3], [không phải].\n\n| Mốc | Ngày |\n|---|---|\n| Ký | 2024 |\n\n- một\n- hai\n",
        };
        var blocks = view.Document.Blocks.ToList();
        Assert.Single(blocks.OfType<Table>());
        Assert.Single(blocks.OfType<List>());
        var text = blocks.OfType<Paragraph>().Last();
        Assert.Equal("Đã ký hợp đồng [E1, E2/T4] và [T3], [không phải].", new TextRange(text.ContentStart, text.ContentEnd).Text);
        var links = text.Inlines.OfType<Bold>().SelectMany(b => b.Inlines).Concat(text.Inlines).OfType<Hyperlink>().ToList();
        foreach (var link in links) link.DoClick();
        Assert.Equal(["E1", "E2/T4", "T3"], opened);
    });
}

public class ThemeServiceTests
{
    /// <summary>
    /// Windows reports a setting change (theme, wallpaper, unlock, an installer) at any moment. The handler used to wait for the
    /// application's dispatcher, which never runs in these tests: the thread that got the event, and every later test on it, hung.
    /// </summary>
    [Fact]
    public async Task A_windows_setting_change_never_waits_for_the_ui()
    {
        Sta.Run(() => { });
        using var theme = new ThemeService();   // follows Windows
        var handled = Task.Run(() => theme.OnSystemPreferenceChanged(this,
            new Microsoft.Win32.UserPreferenceChangedEventArgs(Microsoft.Win32.UserPreferenceCategory.General)));
        Assert.Same(handled, await Task.WhenAny(handled, Task.Delay(TimeSpan.FromSeconds(10))));
        await handled;
    }
}
