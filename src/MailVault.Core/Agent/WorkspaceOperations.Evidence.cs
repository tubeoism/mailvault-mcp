using MailVault.Core.Evidence;

namespace MailVault.Core.Agent;

/// <summary>Evidence: legal holds, evidence packs and .eml fingerprints. Weakening a hold (remove, release) is two-phase.</summary>
public sealed partial class WorkspaceOperations
{
    private HoldService Holds => new(repo);

    public ToolResult CreateHold(string name, string? matter, string? reason)
    {
        var h = Holds.Create(name, matter, reason);
        return new ToolResult(h, NextSteps: [$"Add the emails/threads that matter with add_to_hold (hold_id={h.Id}); emails in an open hold can never be purged."]);
    }

    public IReadOnlyList<HoldInfo> ListHolds(bool includeReleased = true) => Holds.List(includeReleased);

    public ToolResult GetHold(long holdId, int limit = 50, int offset = 0)
    {
        var h = Holds.Require(holdId);
        var emails = Holds.Emails(holdId, Math.Clamp(limit, 1, MaxPage), Math.Max(0, offset));
        var warnings = new List<string>();
        if (emails.Any(e => e.Purged || !e.HasEml)) warnings.Add("Some held emails have no .eml in the store any more (purged before the hold): they cannot go into an evidence pack.");
        return new ToolResult(new { Hold = h, Offset = offset, Emails = emails }, warnings,
            h.IsOpen ? ["start_evidence_export builds a verifiable pack of these emails."] : ["This hold was released; its emails may be purged again."],
            emails.Select(e => e.Citation).ToList());
    }

    public ToolResult AddToHold(long holdId, IReadOnlyCollection<long>? emailIds, IReadOnlyCollection<long>? threadIds, string? note)
    {
        var r = Holds.Add(holdId, emailIds, threadIds, note);
        var warnings = r.NotFound.Count > 0 ? new[] { $"Not found (skipped): {string.Join(", ", r.NotFound)}." } : null;
        return new ToolResult(new { r.HoldId, r.EmailsAdded, r.ThreadsAdded, r.AlreadyHeld, Hold = Holds.Require(holdId) }, warnings);
    }

    /// <summary>Two-phase: without a token only previews which emails would stop being held.</summary>
    public ToolResult RemoveFromHold(long holdId, IReadOnlyCollection<long>? emailIds, IReadOnlyCollection<long>? threadIds, string reason, string? confirmToken)
    {
        var h = Holds.Require(holdId);
        var payload = new { holdId, e = (emailIds ?? []).Order().ToList(), t = (threadIds ?? []).Order().ToList(), reason };
        if (string.IsNullOrWhiteSpace(confirmToken))
        {
            if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("Give a reason (audited).");
            var token = Confirmations.Issue("remove_from_hold", payload);
            return new ToolResult(new WritePreview("remove_from_hold", new { Hold = h.Name, EmailIds = payload.e, ThreadIds = payload.t, Reason = reason },
                token, (int)Setup.ConfirmTokens.DefaultLifetime.TotalMinutes),
                ["These emails will no longer be protected by this hold and may be purged if marked DELETE."],
                ["Show this to the user; only after explicit approval call remove_from_hold again with the same arguments and confirm_token."]);
        }
        Confirmations.Redeem(confirmToken, "remove_from_hold", payload);
        return new ToolResult(new { Removed = Holds.Remove(holdId, emailIds, threadIds, reason), Hold = Holds.Require(holdId) });
    }

    /// <summary>Two-phase: without a token only previews the release.</summary>
    public ToolResult ReleaseHold(long holdId, string reason, string? confirmToken)
    {
        var h = Holds.Require(holdId);
        var payload = new { holdId, reason };
        if (string.IsNullOrWhiteSpace(confirmToken))
        {
            if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("Give a reason (audited).");
            var token = Confirmations.Issue("release_hold", payload);
            return new ToolResult(new WritePreview("release_hold", new { h.Id, h.Name, h.Matter, h.Emails, Reason = reason },
                token, (int)Setup.ConfirmTokens.DefaultLifetime.TotalMinutes),
                [$"Releasing '{h.Name}' ends the protection of {h.Emails} email(s): those marked DELETE may then be purged. The hold and its history stay in the audit log."],
                ["Only release when the matter is closed. Show this to the user; only after explicit approval call release_hold again with the same reason and confirm_token."]);
        }
        Confirmations.Redeem(confirmToken, "release_hold", payload);
        return new ToolResult(Holds.Release(holdId, reason));
    }

    /// <summary>Two-phase: without a token only previews deleting a released hold for good.</summary>
    public ToolResult DeleteHold(long holdId, string reason, string? confirmToken)
    {
        var h = Holds.Require(holdId);
        if (h.IsOpen) throw new InvalidOperationException($"Hold '{h.Name}' is still open: release it first (release_hold), only a released hold can be deleted.");
        var payload = new { holdId, reason };
        if (string.IsNullOrWhiteSpace(confirmToken))
        {
            if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("Give a reason (audited).");
            var token = Confirmations.Issue("delete_hold", payload);
            return new ToolResult(new WritePreview("delete_hold", new { h.Id, h.Name, h.Matter, h.ReleasedUtc, h.Emails, h.Threads, Reason = reason },
                token, (int)Setup.ConfirmTokens.DefaultLifetime.TotalMinutes),
                [$"Deleting '{h.Name}' removes the hold and its list of items for good; only a snapshot stays in the audit log. Evidence packs already exported are not touched."],
                ["Show this to the user; only after explicit approval call delete_hold again with the same reason and confirm_token."]);
        }
        Confirmations.Redeem(confirmToken, "delete_hold", payload);
        var deleted = Holds.Delete(holdId, reason);
        return new ToolResult(new { Deleted = deleted.Id, deleted.Name });
    }

    /// <summary>Background job: evidence pack of a hold and/or emails, in Output\Evidence (or <paramref name="outputFolder"/>).</summary>
    public JobInfo StartEvidenceExport(JobManager jobs, long? holdId, IReadOnlyCollection<long>? emailIds, string? outputFolder, string? label)
    {
        if (holdId is { } h) Holds.Require(h);
        if (holdId is null && (emailIds?.Count ?? 0) == 0) throw new ArgumentException("Give hold_id and/or email_ids.");
        var root = string.IsNullOrWhiteSpace(outputFolder) ? Path.Combine(workspace.OutputRoot, "Evidence") : Path.GetFullPath(outputFolder);
        WorkspaceGuard.EnsureOutsideSources(root, Sources.SourceList.ProtectedRoots(repo));
        return jobs.Start("evidence-export", (progress, ct) =>
        {
            var r = new EvidencePackService(repo, workspace).Export(root, label ?? "", holdId, emailIds, progress, ct);
            return new
            {
                r.Folder, r.Emails, r.Missing, r.ChangedSinceStored, r.ManifestSha256,
                Note = r.ChangedSinceStored > 0
                    ? "Some store copies differ from their recorded fingerprint — see FingerprintCheck in manifest.json before relying on them."
                    : "Pack ready. verify_evidence re-checks it at any time.",
            };
        });
    }

    public EvidenceVerifyResult VerifyEvidence(string folder) => EvidencePackService.Verify(folder);

    /// <summary>Background job: records missing .eml fingerprints; with <paramref name="verifyExisting"/> also re-checks recorded ones.</summary>
    public JobInfo StartFingerprint(JobManager jobs, bool verifyExisting) => jobs.Start("fingerprint", (progress, ct) =>
        new FingerprintService(repo, workspace).Run(verifyExisting, progress, ct));
}
