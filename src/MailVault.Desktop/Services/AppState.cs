using MailVault.Core;
using MailVault.Core.Data;

namespace MailVault.Desktop.Services;

/// <summary>Holds the open workspace (state DB + repository); recreated when the user picks another workspace.</summary>
public sealed class AppState
{
    public AppSettings Settings { get; }
    public Workspace Workspace { get; private set; } = null!;
    public Repository Repo { get; private set; } = null!;
    public event Action? WorkspaceChanged;

    public AppState(AppSettings settings)
    {
        Settings = settings;
        Open(settings.WorkspaceFolder);
    }

    /// <summary>Folders that hold the read-only .pst sources: the workspace and every export must stay outside them.</summary>
    public IReadOnlyList<string> ProtectedSourceFolders => Repo is null
        ? LegacySourceFolder
        : Core.Sources.SourceList.ProtectedRoots(Repo, LegacySourceFolder);

    private IReadOnlyList<string> LegacySourceFolder => string.IsNullOrWhiteSpace(Settings.SourceFolder) ? [] : [Settings.SourceFolder];

    /// <param name="raiseChanged">false when opened off the UI thread: the caller raises <see cref="RaiseWorkspaceChanged"/> on it.</param>
    public void Open(string folder, bool raiseChanged = true)
    {
        var ws = new Workspace(folder, ProtectedSourceFolders);   // throws if inside a read-only source folder
        ws.EnsureCreated();
        var db = new StateDatabase(ws.DatabasePath);
        db.Migrate();
        var repo = new Repository(db);
        // The new workspace's own sources are protected too.
        WorkspaceGuard.EnsureOutsideSources(ws.Root, Core.Sources.SourceList.ProtectedRoots(repo));
        Workspace = ws;
        Repo = repo;
        Settings.WorkspaceFolder = ws.Root;
        if (raiseChanged) WorkspaceChanged?.Invoke();
    }

    /// <summary>Tells every page the workspace changed (UI thread).</summary>
    public void RaiseWorkspaceChanged() => WorkspaceChanged?.Invoke();
}
