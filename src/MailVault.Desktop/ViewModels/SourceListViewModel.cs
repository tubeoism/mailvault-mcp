using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailVault.Core.Sources;
using MailVault.Desktop.Services;

namespace MailVault.Desktop.ViewModels;

/// <summary>One row of the source list: a .pst/.ost file or a folder (searched with its sub-folders).</summary>
public sealed partial class SourceRow : ObservableObject
{
    public required string Path { get; init; }
    public required bool IsFolder { get; init; }
    public required int FileCount { get; init; }
    public required long Bytes { get; init; }
    public bool Exists { get; init; } = true;
    [ObservableProperty] public partial bool Enabled { get; set; }

    public string Name => IsFolder ? Path : System.IO.Path.GetFileName(Path);
    public string Folder => IsFolder ? "" : System.IO.Path.GetDirectoryName(Path) ?? "";
    public string KindText => Loc.T(IsFolder ? "Sources.Kind.Folder" : "Sources.Kind.File");
    public MaterialDesignThemes.Wpf.PackIconKind Icon => IsFolder
        ? MaterialDesignThemes.Wpf.PackIconKind.FolderOutline
        : MaterialDesignThemes.Wpf.PackIconKind.FileOutline;
    public string Details => !Exists ? Loc.T("Sources.Missing")
        : Loc.F("Sources.Details", FileCount, Bytes / 1024d / 1024 / 1024);
}

/// <summary>
/// The list of sources to scan, added from anywhere: whole folders (with sub-folders) or single files. Stored in the
/// workspace (<see cref="SourceList"/>) so the AI tools scan the same files. Removing a row never touches the file.
/// </summary>
public sealed partial class SourceListViewModel : ObservableObject
{
    private readonly AppState _state;
    private readonly IUiDialogs _ui;
    private bool _loading;

    public ObservableCollection<SourceRow> Rows { get; } = [];

    [ObservableProperty] public partial string Summary { get; set; } = "";
    public bool IsEmpty => Rows.Count == 0;

    public SourceListViewModel(AppState state, IUiDialogs ui)
    {
        _state = state;
        _ui = ui;
        state.WorkspaceChanged += Reload;
        Reload();
    }

    public void Reload()
    {
        _loading = true;
        Rows.Clear();
        foreach (var e in SourceList.Load(_state.Repo)) Rows.Add(Row(e));
        _loading = false;
        Update();
    }

    private SourceRow Row(SourceEntry e)
    {
        var folder = Directory.Exists(e.Path);
        var files = SourceList.FilesOf(e.Path);
        long bytes = 0;
        foreach (var f in files)
        {
            try { bytes += new FileInfo(f).Length; } catch (IOException) { }
        }
        var row = new SourceRow
        {
            Path = e.Path, IsFolder = folder, FileCount = files.Count, Bytes = bytes,
            Exists = folder || File.Exists(e.Path), Enabled = e.Enabled,
        };
        row.PropertyChanged += (_, a) =>
        {
            if (a.PropertyName == nameof(SourceRow.Enabled) && !_loading) Save();
        };
        return row;
    }

    /// <summary>Files the next scan reads (enabled rows, expanded; files of disabled rows left out).</summary>
    public IReadOnlyList<string> FilesToScan() => SourceList.FilesToScan(Entries());

    private IEnumerable<SourceEntry> Entries() => Rows.Select(r => new SourceEntry(r.Path, r.Enabled));

    private void Save()
    {
        SourceList.Save(_state.Repo, Entries());
        Update();
    }

    private void Update()
    {
        var files = FilesToScan();
        long bytes = 0;
        foreach (var f in files)
        {
            try { bytes += new FileInfo(f).Length; } catch (IOException) { }
        }
        Summary = Rows.Count == 0 ? Loc.T("Sources.Empty") : Loc.F("Sources.Summary", files.Count, bytes / 1024d / 1024 / 1024);
        OnPropertyChanged(nameof(IsEmpty));
    }

    [RelayCommand]
    private void AddFiles()
    {
        var files = _ui.OpenFiles(Loc.T("Sources.AddFilesTitle"), Loc.T("Sources.FileFilter") + "|*.pst;*.ost");
        if (files.Count > 0) Add(files);
    }

    [RelayCommand]
    private void AddFolder()
    {
        if (_ui.PickFolder(Loc.T("Sources.AddFolderTitle"), null) is { } folder) Add([folder]);
    }

    private void Add(IReadOnlyList<string> paths)
    {
        // The working folder must never sit inside a source folder (sources are read-only).
        foreach (var p in paths)
        {
            var root = Directory.Exists(p) ? p : Path.GetDirectoryName(p) ?? p;
            if (Core.WorkspaceGuard.IsInside(_state.Workspace.Root, root))
            {
                _ui.Error(Loc.T("Sources.Title"), Loc.F("Sources.WorkspaceInside", p));
                return;
            }
        }
        var known = Rows.Select(r => r.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = 0;
        foreach (var p in paths.Select(Path.GetFullPath).Where(p => !known.Contains(p)))
        {
            if (!Directory.Exists(p) && !SourceList.IsMailFile(p)) continue;
            Rows.Add(Row(new SourceEntry(p)));
            added++;
        }
        if (added == 0) { _ui.Info("", Loc.T("Sources.NothingAdded")); return; }
        Save();
    }

    [RelayCommand]
    private void Remove(SourceRow? row)
    {
        if (row is null) return;
        Rows.Remove(row);
        Save();
        _ui.Info("", Loc.F("Sources.Removed", row.Name));
    }

    [RelayCommand]
    private void Refresh() => Reload();

    /// <summary>
    /// Settings written by earlier versions held one source folder and a list of excluded file names: turn them into
    /// list rows once (included files ticked, excluded files unticked), then forget them.
    /// </summary>
    public static void MigrateLegacy(AppState state)
    {
        var s = state.Settings;
        if (string.IsNullOrWhiteSpace(s.SourceFolder)) return;
        if (SourceList.Load(state.Repo).Count == 0 && Directory.Exists(s.SourceFolder))
        {
            var excluded = (s.ExcludedSources ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var entries = Directory.GetFiles(s.SourceFolder).Where(SourceList.IsMailFile).Order(StringComparer.OrdinalIgnoreCase)
                .Select(f => new SourceEntry(f, !excluded.Contains(Path.GetFileName(f))));
            SourceList.Save(state.Repo, entries);
        }
        s.SourceFolder = null;
        s.ExcludedSources = null;
        s.Save();
    }
}
