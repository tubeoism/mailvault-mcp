using PstDistill.Core.Domain;

namespace PstDistill.Core.Ingestion;

public sealed record SourceFolder(string Path, int ItemCount, object Handle);

/// <summary>A message read from a source plus a lazy writer that serialises it (with attachments) as RFC 822 .eml.</summary>
public sealed record SourceEnvelope(SourceMessage Message, Action<Stream> WriteEml);

public sealed record SourceReadResult(SourceEnvelope? Envelope, bool Skipped, string? Error, string SourceKey);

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
