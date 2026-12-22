using System.Security.Cryptography;

namespace MailVault.Core.Attachments;

/// <summary>
/// Write-only stream that hashes (SHA-256) and counts everything written to it, but keeps the bytes only while the total
/// stays within a limit (and only when <paramref name="keep"/> is set). Lets an attachment of any size be fingerprinted with bounded memory.
/// </summary>
internal sealed class BoundedCapture(long maxBytes, bool keep = true) : Stream
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private MemoryStream? _buffer = keep ? new() : null;
    private long _length;

    public override long Length => _length;

    /// <summary>The bytes written (a view of the internal buffer, no copy), or null when they exceeded the limit or are not kept.</summary>
    public ReadOnlyMemory<byte>? Bytes() => _buffer is null ? (ReadOnlyMemory<byte>?)null : _buffer.GetBuffer().AsMemory(0, (int)_buffer.Length);

    public string Sha256() => Convert.ToHexStringLower(_hash.GetCurrentHash());

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        _hash.AppendData(buffer);
        _length += buffer.Length;
        if (_buffer is null) return;
        if (_length > maxBytes) { _buffer.Dispose(); _buffer = null; return; }
        _buffer.Write(buffer);
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Position { get => _length; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _hash.Dispose(); _buffer?.Dispose(); }
        base.Dispose(disposing);
    }
}
