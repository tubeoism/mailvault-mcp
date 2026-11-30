using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailVault.Core;
using MailVault.Core.Evidence;
using MailVault.Desktop.Services;

namespace MailVault.Desktop.ViewModels;

/// <summary>
/// Evidence page: legal holds (create, see what they preserve, release), evidence packs (export, verify) and the
/// fingerprint check of the .eml store. Emails are added to a hold from the Search page or by the AI assistant.
/// </summary>
public sealed partial class EvidenceViewModel : ObservableObject
{
    private readonly AppState _state;
    private readonly IUiDialogs _ui;
    private readonly BackgroundLoader _holds = new();
    private readonly BackgroundLoader _emails = new();

    public ObservableCollection<HoldInfo> Holds { get; } = [];
    public ObservableCollection<HeldEmail> HeldEmails { get; } = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasHold), nameof(CanRelease), nameof(CanDelete))] public partial HoldInfo? SelectedHold { get; set; }
    [ObservableProperty] public partial string NewName { get; set; } = "";
    [ObservableProperty] public partial string NewMatter { get; set; } = "";
    [ObservableProperty] public partial string NewReason { get; set; } = "";
    [ObservableProperty] public partial string ReleaseReason { get; set; } = "";
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string Status { get; set; } = "";

    public bool HasHold => SelectedHold is not null;
    public bool CanRelease => SelectedHold?.IsOpen == true;
    /// <summary>Only a released hold can be deleted.</summary>
    public bool CanDelete => SelectedHold is { IsOpen: false };

    public EvidenceViewModel(AppState state, IUiDialogs ui)
    {
        _state = state;
        _ui = ui;
        state.WorkspaceChanged += Refresh;
    }

    private HoldService Service => new(_state.Repo);

    [RelayCommand]
    public void Refresh() => UiTask.Forget(RefreshAsync());

    public Task RefreshAsync()
    {
        var svc = Service;
        return _holds.RunAsync("Evidence.Refresh", () => svc.List(), list =>
        {
            var keep = SelectedHold?.Id;
            Holds.Clear();
            foreach (var h in list) Holds.Add(h);
            SelectedHold = Holds.FirstOrDefault(h => h.Id == keep) ?? Holds.FirstOrDefault();
        });
    }

    partial void OnSelectedHoldChanged(HoldInfo? value)
    {
        HeldEmails.Clear();
        if (value is null) { _emails.Invalidate(); return; }
        var (svc, id) = (Service, value.Id);
        _emails.Start("Evidence.HeldEmails", () => svc.Emails(id, 2000), list =>
        {
            foreach (var e in list) HeldEmails.Add(e);
        });
    }

    [RelayCommand]
    private async Task Create()
    {
        try
        {
            var (svc, name, matter, reason) = (Service, NewName, NewMatter, NewReason);
            var h = await UiTask.WriteAsync("Evidence.Create", () => svc.Create(name, matter, reason));
            NewName = NewMatter = NewReason = "";
            await RefreshAsync();
            SelectedHold = Holds.FirstOrDefault(x => x.Id == h.Id);
            _ui.Info("", Loc.F("Evidence.Created", h.Name));
        }
        catch (Exception ex) when (Core.Data.SqliteBusy.IsBusy(ex)) { UiTask.ShowBusy(_ui, Loc.T("Evidence.Title"), _state.Workspace, ex); }
        catch (ArgumentException ex) { _ui.Error(Loc.T("Evidence.Title"), ex.Message); }
    }

    [RelayCommand]
    private async Task Release()
    {
        if (SelectedHold is not { IsOpen: true } h) return;
        if (string.IsNullOrWhiteSpace(ReleaseReason)) { _ui.Error(Loc.T("Evidence.Title"), Loc.T("Evidence.ReasonRequired")); return; }
        if (!_ui.Confirm(Loc.T("Evidence.ReleaseTitle"), Loc.F("Evidence.ReleaseConfirm", h.Name, h.Emails))) return;
        var (svc, reason) = (Service, ReleaseReason);
        if (!await UiTask.TryWriteAsync(_ui, Loc.T("Evidence.Title"), _state.Workspace, "Evidence.Release", () => svc.Release(h.Id, reason))) return;
        ReleaseReason = "";
        await RefreshAsync();
    }

    /// <summary>Deletes a released hold for good (asked twice; the audit log keeps a snapshot).</summary>
    [RelayCommand]
    private async Task DeleteHold()
    {
        if (SelectedHold is not { IsOpen: false } h) return;
        if (string.IsNullOrWhiteSpace(ReleaseReason)) { _ui.Error(Loc.T("Evidence.Title"), Loc.T("Evidence.DeleteReasonRequired")); return; }
        if (!_ui.Confirm(Loc.T("Evidence.DeleteTitle"), Loc.F("Evidence.DeleteConfirm", h.Name, h.Emails))) return;
        if (!_ui.Confirm(Loc.T("Evidence.DeleteTitle"), Loc.F("Evidence.DeleteConfirm2", h.Name))) return;
        var (svc, reason) = (Service, ReleaseReason);
        try
        {
            if (!await UiTask.TryWriteAsync(_ui, Loc.T("Evidence.Title"), _state.Workspace, "Evidence.DeleteHold", () => svc.Delete(h.Id, reason))) return;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { _ui.Error(Loc.T("Evidence.Title"), ex.Message); return; }
        ReleaseReason = "";
        _ui.Info("", Loc.F("Evidence.Deleted", h.Name));
        await RefreshAsync();
    }

    [RelayCommand]
    private async Task Export()
    {
        if (SelectedHold is not { } h || IsBusy) return;
        if (h.Emails == 0) { _ui.Info("", Loc.T("Evidence.Empty")); return; }
        IsBusy = true;
        Status = Loc.T("Evidence.Exporting");
        try
        {
            var root = Path.Combine(_state.Workspace.OutputRoot, "Evidence");
            var r = await Task.Run(() =>
            {
                using var lck = WorkspaceLock.Acquire(_state.Workspace, "desktop: evidence pack");
                return new EvidencePackService(_state.Repo, _state.Workspace).Export(root, "", h.Id, null);
            });
            Status = Loc.F("Evidence.Exported", r.Emails, r.Missing, r.ManifestSha256);
            if (r.ChangedSinceStored > 0) _ui.Error(Loc.T("Evidence.Title"), Loc.F("Evidence.ChangedWarning", r.ChangedSinceStored));
            _ui.OpenPath(r.Folder);
            await RefreshAsync();
        }
        catch (WorkspaceBusyException ex) { _ui.Error(Loc.T("Evidence.Title"), Loc.F("Common.WorkspaceBusy", ex.Holder)); Status = ""; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            _ui.Error(Loc.T("Evidence.Title"), ex.Message);
            Status = "";
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private void Verify()
    {
        var folder = _ui.PickFolder(Loc.T("Evidence.PickPack"), Path.Combine(_state.Workspace.OutputRoot, "Evidence"));
        if (folder is null) return;
        try
        {
            var v = EvidencePackService.Verify(folder);
            if (v.Ok) _ui.Info(Loc.T("Evidence.VerifyTitle"), Loc.F("Evidence.VerifyOk", v.Checked, folder));
            else _ui.Error(Loc.T("Evidence.VerifyTitle"), Loc.F("Evidence.VerifyBad", v.Problems.Count) + "\n\n" +
                string.Join("\n", v.Problems.Take(20).Select(p => $"{p.File}: {p.Problem}")));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            _ui.Error(Loc.T("Evidence.VerifyTitle"), ex.Message);
        }
    }

    [RelayCommand]
    private async Task CheckStore()
    {
        if (IsBusy) return;
        IsBusy = true;
        Status = Loc.T("Evidence.Checking");
        try
        {
            var r = await Task.Run(() =>
            {
                using var lck = WorkspaceLock.Acquire(_state.Workspace, "desktop: fingerprint");
                return new FingerprintService(_state.Repo, _state.Workspace).Run(verifyExisting: true);
            });
            Status = Loc.F("Evidence.Checked", r.Hashed, r.Verified, r.Changed.Count, r.Missing);
            if (r.Changed.Count > 0)
                _ui.Error(Loc.T("Evidence.Title"), Loc.F("Evidence.StoreChanged", r.Changed.Count, string.Join(", ", r.Changed.Take(30).Select(i => "E" + i))));
        }
        catch (WorkspaceBusyException ex) { _ui.Error(Loc.T("Evidence.Title"), Loc.F("Common.WorkspaceBusy", ex.Holder)); Status = ""; }
        finally { IsBusy = false; }
    }
}
