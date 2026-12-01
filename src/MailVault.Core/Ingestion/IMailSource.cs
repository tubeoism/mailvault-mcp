using MailVault.Core.Domain;

namespace MailVault.Core.Ingestion;

public sealed record SourceFolder(string Path, int ItemCount, object Handle);

/// <summary>A message read from a source plus a lazy writer that serialises it (with attachments) as RFC 822 .eml.</summary>
/// <param name="HeldBytes">Approximate memory the envelope holds until <see cref="WriteEml"/> runs (a parsed mbox message keeps
/// its attachments; a PST message reads them only when written, so 0). The pipeline flushes a batch once this adds up.</param>
public sealed record SourceEnvelope(SourceMessage Message, Action<Stream> WriteEml, long HeldBytes = 0);

/// <summary>
/// Outcome of reading one item. <see cref="Skipped"/> = not an email (calendar, contact…, class in <see cref="MessageClass"/>);
/// <see cref="FolderError"/> = the folder itself could not be read, so none of its items were seen.
/// </summary>
public sealed record SourceReadResult(SourceEnvelope? Envelope, bool Skipped, string? Error, string SourceKey,
    string? MessageClass = null, bool FolderError = false);

/// <summary>Read-only mail archive (e.g. a .pst file). Implementations must never write to the source.</summary>
public interface IMailSource : IDisposable
{
    string Path { get; }
    IReadOnlyList<SourceFolder> GetFolders();

    /// <summary>Streams the messages of one folder. Keys already in <paramref name="skipKeys"/> are not re-read.</summary>
    IEnumerable<SourceReadResult> ReadFolder(SourceFolder folder, IReadOnlySet<string> skipKeys, CancellationToken ct);
}

public interface IMailSourceFactory
{
    bool CanOpen(string path);
    IMailSource Open(string path);
}
