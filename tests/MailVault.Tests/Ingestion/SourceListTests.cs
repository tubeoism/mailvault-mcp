using MailVault.Core;
using MailVault.Core.Sources;

namespace MailVault.Tests.Ingestion;

public sealed class SourceListTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mailvault-sources-tests", Guid.NewGuid().ToString("N"));
    private readonly TempWorkspace _ws = new();

    public SourceListTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "A", "2024"));
        Directory.CreateDirectory(Path.Combine(_root, "B"));
        foreach (var f in new[] { @"A\2023.pst", @"A\2024\2024.pst", @"A\2024\notes.txt", @"A\Mailbox.ost", @"B\Calendar Items.pst", @"B\Other.pst" })
            File.WriteAllText(Path.Combine(_root, f), "x");
    }

    public void Dispose()
    {
        _ws.Dispose();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private string P(string relative) => Path.Combine(_root, relative);

    [Fact]
    public void Folders_are_searched_with_sub_folders_and_files_can_be_added_one_by_one()
    {
        Assert.Equal([P(@"A\2023.pst"), P(@"A\2024\2024.pst"), P(@"A\Mailbox.ost")], SourceList.FilesOf(P("A")));

        var files = SourceList.FilesToScan([new(P("A")), new(P(@"B\Other.pst")), new(P(@"A\2023.pst"))]);
        Assert.Equal(4, files.Count);                                      // duplicates removed
        Assert.Contains(P(@"B\Other.pst"), files);
        Assert.DoesNotContain(P(@"B\Calendar Items.pst"), files);
    }

    [Fact]
    public void Unticked_entries_are_not_scanned_and_an_unticked_file_is_left_out_of_its_folder()
    {
        var files = SourceList.FilesToScan([new(P("A")), new(P(@"A\Mailbox.ost"), Enabled: false), new(P("B"), Enabled: false)]);
        Assert.Equal([P(@"A\2023.pst"), P(@"A\2024\2024.pst")], files);
    }

    [Fact]
    public void The_list_is_stored_in_the_workspace_and_audited()
    {
        SourceList.Save(_ws.Repo, [new(P("A")), new(P("A") + @"\"), new(P(@"B\Other.pst"), false)]);
        var back = SourceList.Load(_ws.Repo);
        Assert.Equal(2, back.Count);                                       // same folder written twice
        Assert.False(back[1].Enabled);
        Assert.Contains(_ws.Repo.GetAuditLog(10), a => a.Action == "sources.update");
    }

    [Fact]
    public void Every_listed_folder_and_the_folder_of_every_listed_file_is_read_only()
    {
        SourceList.Save(_ws.Repo, [new(P("A")), new(P(@"B\Other.pst"), false)]);
        var roots = SourceList.ProtectedRoots(_ws.Repo);
        Assert.Contains(P("A"), roots);
        Assert.Contains(P("B"), roots);
        Assert.Throws<InvalidOperationException>(() => WorkspaceGuard.EnsureOutsideSources(P(@"A\Output"), roots));
        Assert.Throws<InvalidOperationException>(() => WorkspaceGuard.EnsureOutsideSources(P(@"B\x"), roots));
        WorkspaceGuard.EnsureOutsideSources(Path.Combine(_root, "C"), roots);
    }

    [Fact]
    public void A_source_kept_inside_the_workspace_does_not_lock_the_workspace_but_stays_read_only()
    {
        SourceList.Save(_ws.Repo, [new(Path.Combine(_ws.Root, "import", "old.pst")), new(Path.Combine(_ws.Root, "test.pst"))]);
        var roots = SourceList.ProtectedRoots(_ws.Repo);
        Assert.Equal([Path.Combine(_ws.Root, "import")], roots);           // the workspace folder itself is not listed
        WorkspaceGuard.EnsureOutsideSources(_ws.Root, roots);
        WorkspaceGuard.EnsureOutsideSources(Path.Combine(_ws.Root, "Output"), roots);
        Assert.Throws<InvalidOperationException>(() => WorkspaceGuard.EnsureOutsideSources(Path.Combine(_ws.Root, "import", "out"), roots));
    }

    [Fact]
    public void A_source_folder_below_a_broad_workspace_stays_read_only()
    {
        // Workspace D:\Data style, sources in D:\Data\Archive: exports must still never land in the archive.
        var archive = Path.Combine(_ws.Root, "Archive");
        Directory.CreateDirectory(archive);
        SourceList.Save(_ws.Repo, [new(archive)]);
        Assert.Throws<InvalidOperationException>(() =>
            WorkspaceGuard.EnsureOutsideSources(Path.Combine(archive, "out"), SourceList.ProtectedRoots(_ws.Repo)));
    }

    [Fact]
    public void An_unticked_folder_inside_a_ticked_folder_is_not_scanned()
    {
        var files = SourceList.FilesToScan([new(P("A")), new(P(@"A\2024"), Enabled: false)]);
        Assert.Equal([P(@"A\2023.pst"), P(@"A\Mailbox.ost")], files);
    }

    [Fact]
    public void An_unavailable_source_folder_protects_itself_not_the_folder_above_it()
    {
        SourceList.Save(_ws.Repo, [new(P("Offline"))]);
        var roots = SourceList.ProtectedRoots(_ws.Repo);
        Assert.Equal([P("Offline")], roots);
        WorkspaceGuard.EnsureOutsideSources(Path.Combine(_root, "C"), roots);
    }
}
