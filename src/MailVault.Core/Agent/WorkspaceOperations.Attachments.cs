using MailVault.Core.Attachments;

namespace MailVault.Core.Agent;

/// <summary>Attachment text: extraction job, per-email listing and reading the text of one attachment.</summary>
public sealed partial class WorkspaceOperations
{
    public AttachmentService Attachments => new(repo, workspace);

    /// <summary>Background job: reads the text of the attachments not read yet (all, or the first <paramref name="maxEmails"/> emails).</summary>
    public JobInfo StartExtractAttachments(JobManager jobs, int? maxEmails) => jobs.Start("extract-attachments", (progress, ct) =>
    {
        var r = Attachments.Run(maxEmails is > 0 ? maxEmails : null, progress, ct);
        var p = Attachments.Progress();
        return new { r.Emails, r.Attachments, r.NewTexts, r.ReusedTexts, r.Errors, r.Remaining, Texts = new { p.Ok, p.Empty, p.Unsupported, p.Failed, p.TooLarge } };
    });

    /// <summary>Without <paramref name="ordinal"/>: the attachments of the email and their extraction status; with it: that attachment's text.</summary>
    public ToolResult GetAttachmentText(long emailId, int? ordinal, int maxChars)
    {
        if (ordinal is null)
        {
            var list = Attachments.ForEmail(emailId);
            return new ToolResult(list, null, list.Count == 0
                ? ["No attachment read for this email yet (start_extract_attachments), or it has none."]
                : ["Call again with the ordinal of the attachment to read its text."]);
        }
        var t = Attachments.GetText(emailId, ordinal.Value, maxChars);
        var warnings = t.Status switch
        {
            "ok" => null,
            "empty" => new[] { "No text layer (e.g. a scanned PDF or an image-only document): there is no OCR." },
            "unsupported" => ["This file type is not read (images, legacy .doc/.xls/.ppt, archives…)."],
            "too_large" => ["Larger than attachments.max_mb: not read."],
            _ => ["The text could not be read: " + t.Status],
        };
        return new ToolResult(t, warnings, null, [t.Citation]);
    }
}
