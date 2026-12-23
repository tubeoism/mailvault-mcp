using MailVault.Core;

namespace MailVault.Tests.Setup;

public sealed class UserSettingsFileTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mailvault-settings-tests", Guid.NewGuid().ToString("N"));
    private string NewFolder => Path.Combine(_root, UserSettingsFile.FolderName);
    private string OldFolder => Path.Combine(_root, UserSettingsFile.LegacyFolderName);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private static void WriteSettings(string folder, string workspace, string extra = "")
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "settings.json"),
            "{ \"WorkspaceFolder\": " + System.Text.Json.JsonSerializer.Serialize(workspace) + extra + " }");
    }

    [Fact]
    public void Legacy_settings_are_moved_once_and_the_old_folder_removed_when_empty()
    {
        WriteSettings(OldFolder, @"E:\Mail\ws", ", \"Language\": \"en\"");
        var file = new UserSettingsFile(NewFolder, OldFolder);

        Assert.Equal(@"E:\Mail\ws", file.ReadWorkspaceFolder());   // readable before the app migrates it
        Assert.True(file.MigrateLegacy());
        Assert.True(file.Exists);
        Assert.False(Directory.Exists(OldFolder));
        Assert.Equal(@"E:\Mail\ws", file.ReadWorkspaceFolder());
        Assert.Contains("\"Language\"", File.ReadAllText(file.Path));
        Assert.False(file.MigrateLegacy());
    }

    [Fact]
    public void Old_folder_with_other_files_is_kept_and_an_existing_new_file_wins()
    {
        WriteSettings(OldFolder, @"E:\Old");
        File.WriteAllText(Path.Combine(OldFolder, "keep.txt"), "x");
        WriteSettings(NewFolder, @"E:\New");
        var file = new UserSettingsFile(NewFolder, OldFolder);

        Assert.False(file.MigrateLegacy());
        Assert.Equal(@"E:\New", file.ReadWorkspaceFolder());
        Assert.True(File.Exists(Path.Combine(OldFolder, "keep.txt")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Setup_removes_an_empty_old_folder(bool hasNewSettings)
    {
        Directory.CreateDirectory(OldFolder);
        if (hasNewSettings) WriteSettings(NewFolder, @"E:\New");
        var file = new UserSettingsFile(NewFolder, OldFolder);

        file.RemoveEmptyLegacyFolder();
        Assert.False(Directory.Exists(OldFolder));
        Assert.Equal(hasNewSettings, file.Exists);
        Assert.Equal(hasNewSettings ? @"E:\New" : null, file.ReadWorkspaceFolder());
        file.RemoveEmptyLegacyFolder();   // nothing there: no error
        new UserSettingsFile(NewFolder).RemoveEmptyLegacyFolder();   // redirected settings have no old folder
    }

    [Fact]
    public void Setup_keeps_an_old_folder_whose_settings_are_not_migrated_yet()
    {
        WriteSettings(OldFolder, @"E:\Old");
        var file = new UserSettingsFile(NewFolder, OldFolder);

        file.RemoveEmptyLegacyFolder();
        Assert.Equal(@"E:\Old", file.ReadWorkspaceFolder());
        Assert.True(file.MigrateLegacy());
        Assert.False(Directory.Exists(OldFolder));
    }

    [Fact]
    public void Missing_or_broken_settings_give_no_workspace()
    {
        var file = new UserSettingsFile(NewFolder, OldFolder);
        Assert.Null(file.ReadWorkspaceFolder());
        Directory.CreateDirectory(NewFolder);
        Assert.Null(file.Problem());
        File.WriteAllText(file.Path, "{ not json");
        Assert.Null(file.ReadWorkspaceFolder());
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("{ \"WorkspaceFolder\": 5 }")]
    [InlineData("{ \"WorkspaceFolder\": \"\" }")]
    public void Unreadable_settings_never_mean_the_default_workspace(string json)
    {
        if (Environment.GetEnvironmentVariable("MAILVAULT_WORKSPACE") is not null) return;
        Directory.CreateDirectory(NewFolder);
        var file = new UserSettingsFile(NewFolder);
        File.WriteAllText(file.Path, json);
        Assert.Contains(file.Path, Assert.Throws<InvalidOperationException>(() => Workspace.ResolveDefault(file)).Message);

        WriteSettings(NewFolder, @"E:\Saved");
        using (File.Open(file.Path, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Throws<InvalidOperationException>(() => Workspace.ResolveDefault(file));   // locked by another program
        Assert.Equal(@"E:\Saved", Workspace.ResolveDefault(file));
    }

    [Fact]
    public void Default_workspace_is_in_documents_and_the_saved_folder_is_reused()
    {
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "mailvault-mcp"), Workspace.DefaultRoot);
        if (Environment.GetEnvironmentVariable("MAILVAULT_WORKSPACE") is not null) return;
        WriteSettings(NewFolder, @"E:\Saved");
        Assert.Equal(@"E:\Saved", Workspace.ResolveDefault(new UserSettingsFile(NewFolder)));
        Assert.Equal(Workspace.DefaultRoot, Workspace.ResolveDefault(new UserSettingsFile(Path.Combine(_root, "none"))));
    }
}
