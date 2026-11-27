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
    public IReadOnlyList<string> ProtectedSourceFolders =>
        new[] { Settings.SourceFolder, Workspace.DefaultSourceFolder }.Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public void Open(string folder)
    {
        var ws = new Workspace(folder, ProtectedSourceFolders);   // throws if inside the read-only source folder
        ws.EnsureCreated();
        var db = new StateDatabase(ws.DatabasePath);
        db.Migrate();
        Workspace = ws;
        Repo = new Repository(db);
        Settings.WorkspaceFolder = ws.Root;
        WorkspaceChanged?.Invoke();
    }
}
