using System.Windows;
using MailVault.Core;
using MailVault.Desktop.Services;

namespace MailVault.Desktop.Views;

/// <summary>
/// Switching to another workspace folder: move the data there, copy it (old folder kept), or just open the new folder.
/// The copy runs in the background with progress; the caller opens the new folder when <see cref="Completed"/> is true.
/// </summary>
public partial class WorkspaceMoveWindow : Window
{
    private readonly Workspace _from;
    private readonly string _to;
    private readonly IReadOnlyList<string> _protected;
    private readonly IReadOnlyList<string> _sourcePaths;
    private CancellationTokenSource? _cts;

    public bool Completed { get; private set; }
    public WorkspaceMoveMode Mode { get; private set; }
    public WorkspaceMoveResult? Result { get; private set; }

    /// <param name="sourcePaths">Listed and scanned source files/folders: a Move is refused when one lies inside the workspace.</param>
    public WorkspaceMoveWindow(Workspace from, string to, IReadOnlyList<string> protectedSources, IReadOnlyList<string> sourcePaths)
    {
        InitializeComponent();
        _from = from;
        _to = to;
        _protected = protectedSources;
        _sourcePaths = sourcePaths;
        FromText.Text = from.Root;
        ToText.Text = to;
        CancelButton.Click += (_, _) =>
        {
            if (_cts is not null) _cts.Cancel();
            else Close();
        };
        Closing += (_, e) => { if (_cts is not null) e.Cancel = true; };
    }

    private async void OnRun(object sender, RoutedEventArgs e)
    {
        Mode = MoveOption.IsChecked == true ? WorkspaceMoveMode.Move
            : CopyOption.IsChecked == true ? WorkspaceMoveMode.Copy
            : WorkspaceMoveMode.OpenOnly;
        try
        {
            WorkspaceMover.Validate(_from.Root, _to, _protected, Mode, _sourcePaths);
        }
        catch (InvalidOperationException ex)
        {
            MessageBox.Show(this, Explain(ex), Loc.T("Move.Title"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (Mode == WorkspaceMoveMode.OpenOnly) { Completed = true; Close(); return; }

        WorkspaceLock held;
        try { held = WorkspaceLock.Acquire(_from, "move workspace"); }
        catch (WorkspaceBusyException ex)
        {
            MessageBox.Show(this, Loc.F("Common.WorkspaceBusy", ex.Holder), Loc.T("Move.Title"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        Options.IsEnabled = false;
        RunButton.IsEnabled = false;
        ProgressPanel.Visibility = Visibility.Visible;
        _cts = new CancellationTokenSource();
        var progress = new Progress<WorkspaceMoveProgress>(p =>
        {
            Progress.Value = p.BytesTotal == 0 ? 1 : (double)p.BytesDone / p.BytesTotal;
            ProgressText.Text = Loc.F("Move.Progress", p.FilesDone, p.FilesTotal, p.BytesDone / 1024d / 1024 / 1024, p.BytesTotal / 1024d / 1024 / 1024);
        });
        try
        {
            using (held)
            {
                var mode = Mode;
                var token = _cts.Token;
                var sources = _sourcePaths;
                Result = await Task.Run(() => WorkspaceMover.Transfer(_from.Root, _to, mode, _protected, progress, token, sources));
            }
            if (Mode == WorkspaceMoveMode.Move && Result?.OldFolderKept == false) WorkspaceMover.RemoveLeftover(_from.Root);
            Completed = true;
            _cts = null;
            Close();
        }
        catch (OperationCanceledException)
        {
            _cts = null;
            MessageBox.Show(this, Loc.T("Move.Cancelled"), Loc.T("Move.Title"), MessageBoxButton.OK, MessageBoxImage.Information);
            Close();
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _cts = null;
            MessageBox.Show(this, Loc.F("Move.Failed", ex.Message), Loc.T("Move.Title"), MessageBoxButton.OK, MessageBoxImage.Error);
            Close();
        }
    }

    private static string Explain(InvalidOperationException ex) => ex is WorkspaceMoveException m
        ? Loc.T("Move." + m.Reason)
        : Loc.T("Move.InSource");
}
