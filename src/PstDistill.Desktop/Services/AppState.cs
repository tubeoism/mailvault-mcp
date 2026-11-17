using PstDistill.Core;
using PstDistill.Core.Data;

namespace PstDistill.Desktop.Services;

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

    public void Open(string folder)
    {
        var ws = new Workspace(folder, [Settings.SourceFolder]);   // throws if inside the read-only source folder
        ws.EnsureCreated();
        var db = new StateDatabase(ws.DatabasePath);
        db.Migrate();
        Workspace = ws;
        Repo = new Repository(db);
        Repo.SetSetting("ai.threshold", Settings.Threshold.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Settings.WorkspaceFolder = ws.Root;
        WorkspaceChanged?.Invoke();
    }
}
