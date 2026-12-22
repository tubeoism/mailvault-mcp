using MailVault.Core.Domain;
using MailVault.Core.Setup;
using MailVault.Desktop.Services;
using MailVault.Desktop.ViewModels;
using MailVault.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace MailVault.Desktop.Tests;

/// <summary>The pages that change data, driven as the user does (commands and bound properties), on a sample workspace.</summary>
public class ViewModelTests
{
    // ------------------------------------------------------------------ export and clean-up
    [Fact]
    public Task Export_writes_only_the_ticked_branches() => UiSession.RunAsync(async () =>
    {
        using var ws = await SampleWorkspace.SeedAsync(_ => 5);
        var ui = new FakeDialogs();
        var vm = new ExportViewModel(SampleWorkspace.Open(ws), ui);
        await vm.RefreshAsync();
        var client = vm.Tree.Single(t => t.Node.Group == ThreadGroup.Client);
        client.Children.Single(c => c.Name == "ABC").IsChecked = false;
        Assert.Null(client.IsChecked);

        await vm.ExportCommand.ExecuteAsync(null);
        Assert.Empty(ui.Errors);
        Assert.Single(ui.Infos);
        Assert.True(Directory.Exists(Path.Combine(vm.OutputFolder, "CLIENT", "Delta")));
        Assert.False(Directory.Exists(Path.Combine(vm.OutputFolder, "CLIENT", "ABC")));
        Assert.False(vm.IsBusy);
        // The choice survives the refresh that follows an export.
        Assert.False(vm.Tree.Single(t => t.Node.Group == ThreadGroup.Client).Children.Single(c => c.Name == "ABC").IsChecked);

        vm.TickAllCommand.Execute("false");
        await vm.ExportCommand.ExecuteAsync(null);
        Assert.Equal(Loc.T("Export.ScopeNone"), ui.Infos[^1]);
    });

    [Fact]
    public Task Purge_needs_two_confirmations() => UiSession.RunAsync(async () =>
    {
        using var ws = await SampleWorkspace.SeedAsync(_ => 1);
        var ui = new FakeDialogs { Answer = n => n == 0 };                      // yes, then no
        var vm = new ExportViewModel(SampleWorkspace.Open(ws), ui);
        int Files() => Directory.GetFiles(ws.Workspace.StoreRoot, "*.eml", SearchOption.AllDirectories).Length;
        Assert.Equal(4, Files());

        await vm.PurgeCommand.ExecuteAsync(null);
        Assert.Equal(2, ui.Confirms.Count);
        Assert.Equal(4, Files());

        ui.Answer = _ => true;
        await vm.PurgeCommand.ExecuteAsync(null);
        Assert.Equal(0, Files());
        Assert.Empty(ui.Errors);

        ws.Repo.SetSetting(WorkspaceSettings.PurgeEnabled, "false");
        await vm.RefreshAsync();
        Assert.False(vm.PurgeCommand.CanExecute(null));
    });

    // ------------------------------------------------------------------ review
    [Fact]
    public Task Review_stores_manual_decisions_and_undoes_them() => UiSession.RunAsync(async () =>
    {
        using var ws = await SampleWorkspace.SeedAsync(_ => 5);
        var ui = new FakeDialogs();
        var vm = new ReviewViewModel(SampleWorkspace.Open(ws), ui);
        await vm.ReloadAsync();
        var threads = vm.ThreadsView.Cast<Core.Data.ThreadListItem>().ToList();
        Assert.Equal(3, threads.Count);

        vm.SelectedThread = threads.Single(t => t.EmailCount == 2);
        await UiSession.Until(() => vm.Emails.Count == 2, "emails of the thread");
        Assert.Same(vm.Emails[0], vm.SelectedEmail);
        Assert.True(vm.IsAnalysed);

        Disposition?[] Stored() => [.. ws.Repo.GetThreadEmailsWithAssessments(vm.SelectedThread!.Id).Select(x => x.Assessment!.OverrideDisposition)];
        await vm.DeleteAllCommand.ExecuteAsync(null);
        Assert.Equal([Disposition.Delete, Disposition.Delete], Stored());
        Assert.All(vm.Emails, e => Assert.True(e.IsOverridden && !e.IsKeep));

        // Back to what the AI decided: the override is removed, not replaced by a manual KEEP.
        await vm.Emails[0].ToggleCommand.ExecuteAsync(null);
        Assert.Equal([null, Disposition.Delete], Stored());
        Assert.False(vm.Emails[0].IsOverridden);
        Assert.Empty(ui.Errors);
    });

    [Fact]
    public Task Review_filters_by_group_and_label() => UiSession.RunAsync(async () =>
    {
        using var ws = await SampleWorkspace.SeedAsync();
        var vm = new ReviewViewModel(SampleWorkspace.Open(ws), new FakeDialogs());
        await vm.ReloadAsync();
        int Count() => vm.ThreadsView.Cast<object>().Count();

        vm.SelectedGroupFilter = vm.GroupFilterOptions.Single(o => o.Value == ThreadGroup.Client);
        await UiSession.Until(() => Count() == 2, "client threads");
        vm.Labels.Client.Options.Single(o => o.Value == "Delta").IsChecked = true;   // applies by itself after a moment
        await UiSession.Until(() => Count() == 1, "threads of Delta");

        vm.SelectedGroupFilter = vm.GroupFilterOptions.Single(o => o.Value == ThreadGroup.Internal);
        await UiSession.Until(() => vm.ThreadsView.Cast<Core.Data.ThreadListItem>().Select(t => t.Subject).SequenceEqual(["Lịch họp nội bộ"]), "internal threads");
        Assert.False(vm.Labels.Client.IsEnabled);
    });

    // ------------------------------------------------------------------ settings
    private sealed class FakeStartup : IStartupRegistration
    {
        public bool Enabled { get; private set; }
        public bool Fail { get; set; }
        public bool IsEnabled() => Enabled;
        public void Set(bool enabled)
        {
            if (Fail) throw new UnauthorizedAccessException("denied");
            Enabled = enabled;
        }
    }

    private static (SettingsViewModel Vm, FakeDialogs Ui, FakeStartup Startup) Settings(TempWorkspace ws)
    {
        var (ui, startup) = (new FakeDialogs(), new FakeStartup());
        var settings = new AppSettings { WorkspaceFolder = ws.Root, MinimizeToTray = true };
        var services = new ServiceCollection()
            .AddSingleton(settings).AddSingleton(new AppState(settings)).AddSingleton<ThemeService>()
            .AddSingleton<IUiDialogs>(ui).AddSingleton<IStartupRegistration>(startup).AddSingleton<UpdateService>()
            .AddSingleton<AssistantViewModel>().AddSingleton<SearchViewModel>().AddSingleton<ServiceLinesViewModel>()
            .AddSingleton<SourceListViewModel>().AddSingleton<IngestViewModel>().AddSingleton<ExportViewModel>().AddSingleton<SettingsViewModel>();
        return (services.BuildServiceProvider().GetRequiredService<SettingsViewModel>(), ui, startup);
    }

    [Fact]
    public Task Settings_are_saved_and_the_keep_level_is_applied() => UiSession.RunAsync(async () =>
    {
        using var ws = await SampleWorkspace.SeedAsync(_ => 3);
        var (vm, ui, _) = Settings(ws);
        await vm.RefreshAsync();
        Assert.Equal(3, vm.Threshold);
        Assert.False(vm.KeepDirty);
        Assert.Equal(4, ws.Repo.GetStats().Keep);

        vm.FirmName = "Acme Firm";
        await vm.SaveGeneralCommand.ExecuteAsync(null);
        Assert.Equal("Acme Firm", WorkspaceSettings.Get(ws.Repo, WorkspaceSettings.FirmName));

        vm.Threshold = 4;
        vm.KeepColdTier = true;
        Assert.True(vm.KeepDirty);
        Assert.False(vm.Levels.Single(l => l.Score == 3).IsKept);
        await vm.SaveKeepCommand.ExecuteAsync(null);
        Assert.False(vm.KeepDirty);
        Assert.Equal((0L, 4L), (ws.Repo.GetStats().Keep, ws.Repo.GetStats().Delete));
        Assert.False(WorkspaceSettings.GetBool(ws.Repo, WorkspaceSettings.PurgeEnabled));
        Assert.Empty(ui.Errors);
        Assert.Empty(ui.Confirms);                                              // same criteria: nothing to score again
    });

    [Fact]
    public Task Retention_rules_are_added_and_removed_after_a_question() => UiSession.RunAsync(async () =>
    {
        using var ws = await SampleWorkspace.SeedAsync(_ => 1);
        var (vm, ui, _) = Settings(ws);
        await vm.RefreshAsync();
        vm.NewRuleAction = vm.RuleActions.Single(a => a.Value == "KEEP");
        vm.NewRuleKind = vm.RuleKinds.Single(k => k.Value == "client");
        vm.NewRuleValue = "Delta";
        await vm.AddRuleCommand.ExecuteAsync(null);
        Assert.Equal(2, ws.Repo.GetStats().Keep);
        var row = Assert.Single(vm.Rules);

        ui.Answer = _ => false;
        await vm.RemoveRuleCommand.ExecuteAsync(row);
        Assert.Single(vm.Rules);
        ui.Answer = _ => true;
        await vm.RemoveRuleCommand.ExecuteAsync(row);
        Assert.Empty(vm.Rules);
        Assert.Equal(0, ws.Repo.GetStats().Keep);
    });

    [Fact]
    public Task Start_with_Windows_reports_a_refusal() => UiSession.RunAsync(async () =>
    {
        using var ws = await SampleWorkspace.SeedAsync();
        var (vm, ui, startup) = Settings(ws);
        vm.StartWithWindows = true;
        Assert.True(startup.Enabled && vm.StartWithWindows);
        startup.Fail = true;
        vm.StartWithWindows = false;
        Assert.True(vm.StartWithWindows);
        Assert.Equal(["denied"], ui.Errors);
    });
}
