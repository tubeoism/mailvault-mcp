using MailVault.Core.Data;

namespace MailVault.Tests.Data;

public class RestoreTests
{
    [Fact]
    public void A_backup_can_be_put_back_and_the_replaced_database_is_kept()
    {
        using var ws = new TempWorkspace();
        ws.Repo.SetSetting("ai.threshold", "4");
        var backup = ws.Repo.Db.Backup("test");
        ws.Repo.SetSetting("ai.threshold", "2");

        var r = WorkspaceRestore.Restore(ws.Workspace, backup);
        Assert.Equal("4", new Repository(new StateDatabase(ws.Workspace.DatabasePath)).GetSetting("ai.threshold"));
        Assert.True(File.Exists(r.PreviousSavedAs));

        var junk = Path.Combine(ws.Root, "not-a-db.db");
        File.WriteAllText(junk, "x");
        Assert.ThrowsAny<Exception>(() => WorkspaceRestore.Restore(ws.Workspace, junk));
        Assert.Equal("4", new Repository(new StateDatabase(ws.Workspace.DatabasePath)).GetSetting("ai.threshold"));
    }
}
