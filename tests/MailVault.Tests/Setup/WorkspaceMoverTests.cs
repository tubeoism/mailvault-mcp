using MailVault.Core;
using MailVault.Core.Data;

namespace MailVault.Tests.Setup;

public sealed class WorkspaceMoverTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mailvault-move-tests", Guid.NewGuid().ToString("N"));
    private readonly TempWorkspace _ws = new();
    private const string Eml = "From: an@acmefirm.com\r\n\r\nHello";

    public WorkspaceMoverTests()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(Path.Combine(_ws.Root, "store", "2024"));
        File.WriteAllText(Path.Combine(_ws.Root, "store", "2024", "a.eml"), Eml);
        Directory.CreateDirectory(Path.Combine(_ws.Root, "Output"));
        _ws.Repo.SetSetting("ai.threshold", "4");
    }

    public void Dispose()
    {
        _ws.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private static Repository Open(string folder)
    {
        var db = new StateDatabase(Path.Combine(folder, StateDatabase.FileName));
        db.Migrate();
        return new Repository(db);
    }

    [Fact]
    public void Move_copies_everything_verifies_and_deletes_the_old_folder()
    {
        var to = Path.Combine(_root, "new");
        var seen = new List<WorkspaceMoveProgress>();
        var r = WorkspaceMover.Transfer(_ws.Root, to, WorkspaceMoveMode.Move, [], new SyncProgress(seen.Add));

        Assert.False(r.OldFolderKept);
        Assert.False(Directory.Exists(_ws.Root));
        Assert.Equal(Eml, File.ReadAllText(Path.Combine(to, "store", "2024", "a.eml")));
        Assert.True(Directory.Exists(Path.Combine(to, "Output")));
        Assert.Equal("4", Open(to).GetSetting("ai.threshold"));
        Assert.Equal(r.Files, seen[^1].FilesTotal);
        Assert.Equal(seen[^1].BytesTotal, seen[^1].BytesDone);
    }

    [Fact]
    public void Copy_keeps_the_old_folder()
    {
        var to = Path.Combine(_root, "copy");
        WorkspaceMover.Transfer(_ws.Root, to, WorkspaceMoveMode.Copy, []);
        Assert.True(File.Exists(Path.Combine(_ws.Root, "store", "2024", "a.eml")));
        Assert.True(File.Exists(Path.Combine(to, "store", "2024", "a.eml")));
        Assert.Equal("4", Open(to).GetSetting("ai.threshold"));
    }

    [Fact]
    public void Target_must_be_empty_outside_the_workspace_and_outside_the_sources()
    {
        var full = Path.Combine(_root, "full");
        Directory.CreateDirectory(full);
        File.WriteAllText(Path.Combine(full, "x.txt"), "x");
        Assert.Equal(WorkspaceMoveError.NotEmpty,
            Assert.Throws<WorkspaceMoveException>(() => WorkspaceMover.Validate(_ws.Root, full, [], WorkspaceMoveMode.Move)).Reason);
        Assert.Equal(WorkspaceMoveError.Nested,
            Assert.Throws<WorkspaceMoveException>(() => WorkspaceMover.Validate(_ws.Root, Path.Combine(_ws.Root, "sub"), [], WorkspaceMoveMode.Copy)).Reason);
        Assert.Equal(WorkspaceMoveError.SameFolder,
            Assert.Throws<WorkspaceMoveException>(() => WorkspaceMover.Validate(_ws.Root, _ws.Root, [], WorkspaceMoveMode.Move)).Reason);

        var source = Path.Combine(_root, "pst");
        var ex = Assert.Throws<InvalidOperationException>(() =>
            WorkspaceMover.Validate(_ws.Root, Path.Combine(source, "ws"), [source], WorkspaceMoveMode.OpenOnly));
        Assert.IsNotType<WorkspaceMoveException>(ex);

        // A non-empty folder can still be opened as is; nothing is copied.
        Assert.Equal(0, WorkspaceMover.Transfer(_ws.Root, full, WorkspaceMoveMode.OpenOnly, []).Files);
        Assert.True(File.Exists(Path.Combine(_ws.Root, "store", "2024", "a.eml")));
    }

    [Fact]
    public void Cancelled_copy_leaves_the_old_folder_and_no_partial_target()
    {
        var to = Path.Combine(_root, "cancel");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => WorkspaceMover.Transfer(_ws.Root, to, WorkspaceMoveMode.Move, [], null, cts.Token));
        Assert.True(File.Exists(Path.Combine(_ws.Root, "store", "2024", "a.eml")));
        Assert.False(Directory.Exists(to));
    }

    /// <summary>Progress&lt;T&gt; posts to the thread pool; the test needs the reports synchronously.</summary>
    private sealed class SyncProgress(Action<WorkspaceMoveProgress> report) : IProgress<WorkspaceMoveProgress>
    {
        public void Report(WorkspaceMoveProgress value) => report(value);
    }

    [Fact]
    public void Move_is_refused_when_a_source_lies_inside_the_workspace_but_copy_is_allowed()
    {
        var pst = Path.Combine(_ws.Root, "import", "old.pst");
        Directory.CreateDirectory(Path.GetDirectoryName(pst)!);
        File.WriteAllText(pst, "x");
        Assert.Equal(WorkspaceMoveError.SourcesInside, Assert.Throws<WorkspaceMoveException>(() =>
            WorkspaceMover.Transfer(_ws.Root, Path.Combine(_root, "m"), WorkspaceMoveMode.Move, [], sourcePaths: [pst])).Reason);
        Assert.True(File.Exists(pst));
        WorkspaceMover.Transfer(_ws.Root, Path.Combine(_root, "c"), WorkspaceMoveMode.Copy, [], sourcePaths: [pst]);
        Assert.True(File.Exists(pst));
    }

    [Fact]
    public void Nothing_is_copied_or_deleted_while_another_program_has_the_database_open()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var db = Path.Combine(_ws.Root, StateDatabase.FileName);
        using (new FileStream(db, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))   // e.g. an MCP server
        {
            var to = Path.Combine(_root, "busy");
            Assert.Equal(WorkspaceMoveError.InUse, Assert.Throws<WorkspaceMoveException>(() =>
                WorkspaceMover.Transfer(_ws.Root, to, WorkspaceMoveMode.Move, [])).Reason);
            Assert.False(Directory.Exists(to));
        }
        Assert.True(File.Exists(Path.Combine(_ws.Root, "store", "2024", "a.eml")));
    }

    [Fact]
    public void Move_while_the_workspace_lock_is_held_empties_the_old_folder_and_the_lock_file_goes_afterwards()
    {
        var to = Path.Combine(_root, "locked");
        WorkspaceMoveResult r;
        using (WorkspaceLock.Acquire(_ws.Workspace, "move workspace"))
            r = WorkspaceMover.Transfer(_ws.Root, to, WorkspaceMoveMode.Move, []);
        Assert.False(r.OldFolderKept);
        Assert.Equal([WorkspaceLock.FileName], Directory.EnumerateFileSystemEntries(_ws.Root).Select(Path.GetFileName));
        WorkspaceMover.RemoveLeftover(_ws.Root);
        Assert.False(Directory.Exists(_ws.Root));
        Assert.False(File.Exists(Path.Combine(to, WorkspaceLock.FileName)));
    }

    internal static bool Junction(string link, string target)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            { CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        p.WaitForExit();
        return p.ExitCode == 0;
    }

    [Fact]
    public void The_new_folder_may_not_reach_the_current_workspace_through_a_link()
    {
        string inside = Path.Combine(_root, "to-workspace"), above = Path.Combine(_root, "to-parent"), child = Path.Combine(_ws.Root, "store");
        Assert.True(Junction(inside, _ws.Root));
        Assert.True(Junction(above, Path.GetDirectoryName(_ws.Root)!));
        try
        {
            WorkspaceMoveError Refused(string to, string? from = null) => Assert.Throws<WorkspaceMoveException>(() =>
                WorkspaceMover.Validate(from ?? _ws.Root, to, [], WorkspaceMoveMode.Move)).Reason;
            Assert.Equal(WorkspaceMoveError.SameFolder, Refused(inside));
            Assert.Equal(WorkspaceMoveError.Nested, Refused(Path.Combine(inside, "new")));                // really a folder of the workspace
            Assert.Equal(WorkspaceMoveError.Nested, Refused(above));                                      // really holds the workspace
            Assert.Equal(WorkspaceMoveError.Nested, Refused(_ws.Root, from: Path.Combine(inside, Path.GetFileName(child))));
            WorkspaceMover.Validate(_ws.Root, Path.Combine(_root, "free"), [], WorkspaceMoveMode.Move);
        }
        finally
        {
            Directory.Delete(inside);                                                                    // the link only
            Directory.Delete(above);
        }
    }

    [Theory]
    [InlineData(WorkspaceMoveMode.Move)]
    [InlineData(WorkspaceMoveMode.Copy)]
    public void A_linked_folder_in_the_workspace_is_never_followed(WorkspaceMoveMode mode)
    {
        var archive = Path.Combine(_root, "archive");
        Directory.CreateDirectory(archive);
        var pst = Path.Combine(archive, "2024.pst");
        File.WriteAllText(pst, "x");
        var link = Path.Combine(_ws.Root, "import");
        Assert.True(Junction(link, archive));
        try
        {
            var to = Path.Combine(_root, "linked");
            Assert.Equal(WorkspaceMoveError.Links, Assert.Throws<WorkspaceMoveException>(() =>
                WorkspaceMover.Transfer(_ws.Root, to, mode, [])).Reason);
            Assert.False(Directory.Exists(to));
            Assert.True(File.Exists(pst));
        }
        finally { Directory.Delete(link); }                                  // the link only
    }

    [Fact]
    public void A_link_into_a_source_folder_counts_as_the_source_folder()
    {
        var archive = Path.Combine(_root, "archive");
        Directory.CreateDirectory(archive);
        var link = Path.Combine(_root, "shortcut");
        Assert.True(Junction(link, archive));
        try
        {
            Assert.Throws<InvalidOperationException>(() => WorkspaceGuard.EnsureOutsideSource(Path.Combine(link, "out", "new"), archive));
            Assert.Throws<InvalidOperationException>(() => WorkspaceGuard.EnsureOutsideSource(Path.Combine(archive, "out"), link));
            WorkspaceGuard.EnsureOutsideSource(Path.Combine(_root, "elsewhere"), archive);
        }
        finally { Directory.Delete(link); }
    }
}
