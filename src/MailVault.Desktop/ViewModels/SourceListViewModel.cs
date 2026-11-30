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

    /// <summary>What the folders hold: the files of each entry and their sizes, found in one walk off the UI thread.</summary>
    private sealed record Scan(IReadOnlyList<string> Files, IReadOnlyDictionary<string, IReadOnlyList<string>> PerEntry,
        IReadOnlyDictionary<string, long> Sizes)
    {
        public long Bytes(IEnumerable<string> files) => files.Sum(f => Sizes.GetValueOrDefault(f));

        public static Scan Of(IReadOnlyList<SourceEntry> entries)
        {
            var (files, per) = SourceList.Expand(entries);
            var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in per.Values.SelectMany(x => x))
            {
                if (sizes.ContainsKey(f)) continue;
                try { sizes[f] = new FileInfo(f).Length; } catch (IOException) { sizes[f] = 0; }
            }
            return new Scan(files, per, sizes);
        }
    }

    private int _generation;

    public void Reload() => _ = ReloadAsync();

    private async Task ReloadAsync()
    {
        var repo = _state.Repo;
        var generation = ++_generation;
        var (entries, scan) = await UiTask.ReadAsync("Sources.Reload", () =>
        {
            var list = SourceList.Load(repo);
            return (list, Scan.Of(list));
        });
        if (generation != _generation) return;   // a newer reload or change is on its way
        _loading = true;
        Rows.Clear();
        foreach (var e in entries) Rows.Add(Row(e, scan));
        _loading = false;
        ShowSummary(scan);
    }

    private SourceRow Row(SourceEntry e, Scan scan)
    {
        var folder = Directory.Exists(e.Path);
        var files = scan.PerEntry.GetValueOrDefault(e.Path) ?? [];
        var row = new SourceRow
        {
            Path = e.Path, IsFolder = folder, FileCount = files.Count, Bytes = scan.Bytes(files),
            Exists = folder || File.Exists(e.Path), Enabled = e.Enabled,
        };
        row.PropertyChanged += (_, a) =>
        {
            if (a.PropertyName == nameof(SourceRow.Enabled) && !_loading) Save();
        };
        return row;
    }

    /// <summary>Files the next scan reads (enabled rows, expanded; files of disabled rows left out).</summary>
    public IReadOnlyList<string> FilesToScan() => SourceList.FilesToScan(SourceList.Load(_state.Repo));   // every change is saved at once

    private IEnumerable<SourceEntry> Entries() => Rows.Select(r => new SourceEntry(r.Path, r.Enabled));

    /// <summary>Stores the list, then re-reads it (rows, counts and summary are refreshed in the background).</summary>
    private void Save() => UiTask.Forget(SaveAsync(Entries().ToList()));

    private async Task SaveAsync(IReadOnlyList<SourceEntry> entries)
    {
        var repo = _state.Repo;
        await UiTask.TryWriteAsync(_ui, Loc.T("Sources.Title"), _state.Workspace, "Sources.Save", () => SourceList.Save(repo, entries));
        Reload();   // shows what is stored (also after a refused save)
    }

    private void ShowSummary(Scan scan)
    {
        Summary = Rows.Count == 0 ? Loc.T("Sources.Empty") : Loc.F("Sources.Summary", scan.Files.Count, scan.Bytes(scan.Files) / 1024d / 1024 / 1024);
        OnPropertyChanged(nameof(IsEmpty));
    }

    [RelayCommand]
    private void AddFiles()
    {
        var files = _ui.OpenFiles(Loc.T("Sources.AddFilesTitle"), Loc.T("Sources.FileFilter") + "|*.pst;*.ost;*.mbox");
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
        var added = new List<SourceEntry>();
        foreach (var p in paths.Select(x => Path.TrimEndingDirectorySeparator(Path.GetFullPath(x))).Where(p => !known.Contains(p)))
        {
            if (!Directory.Exists(p) && !SourceList.IsMailFile(p)) continue;
            if (known.Add(p)) added.Add(new SourceEntry(p));
        }
        if (added.Count == 0) { _ui.Info("", Loc.T("Sources.NothingAdded")); return; }
        UiTask.Forget(SaveAsync(Entries().Concat(added).ToList()));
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
    /// list rows once (the folder itself, so files added to it later are still scanned, plus the excluded files unticked),
    /// then forget them. While the folder cannot be reached (drive not connected) the old settings are kept for next time.
    /// </summary>
    public static void MigrateLegacy(AppState state)
    {
        var s = state.Settings;
        if (string.IsNullOrWhiteSpace(s.SourceFolder)) return;
        if (SourceList.Load(state.Repo).Count == 0)
        {
            if (!Directory.Exists(s.SourceFolder)) return;
            List<SourceEntry> entries = [new(s.SourceFolder)];
            entries.AddRange((s.ExcludedSources ?? [])
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => Path.Combine(s.SourceFolder, n))
                .Where(File.Exists)
                .Select(f => new SourceEntry(f, Enabled: false)));
            SourceList.Save(state.Repo, entries);
        }
        s.SourceFolder = null;
        s.ExcludedSources = null;
        s.Save();
    }
}
