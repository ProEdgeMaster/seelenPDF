using System.Security.Cryptography;

namespace Seelen.PrintSupport.Core.Diagnostics;

/// <summary>
/// Pass-through write stream that computes SHA-256 incrementally when writes are strictly sequential.
/// If a caller (such as a PDF writer) seeks backwards to patch offsets, <see cref="CanTrustHash"/> becomes false
/// so the caller can fall back to hashing the finalized file.
/// </summary>
public sealed class HashingWriteStream(Stream inner) : Stream
{
    private IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private long _expectedPosition;
    private bool _broken;

    public long BytesWritten { get; private set; }
    public bool CanTrustHash => !_broken && BytesWritten > 0;

    public string GetHashHex()
    {
        if (_broken) throw new InvalidOperationException("Stream was written non-sequentially.");
        return Convert.ToHexStringLower(_hash.GetCurrentHash());
    }

    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => inner.CanWrite;
    public override long Length => inner.Length;

    public override long Position
    {
        get => inner.Position;
        set
        {
            if (value == 0 && inner.Length == 0)
            {
                ResetHash();
            }
            else if (value != _expectedPosition)
            {
                _broken = true;
            }
            inner.Position = value;
        }
    }

    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

    public override long Seek(long offset, SeekOrigin origin)
    {
        var pos = inner.Seek(offset, origin);
        if (pos != _expectedPosition) _broken = true;
        return pos;
    }

    public override void SetLength(long value)
    {
        inner.SetLength(value);
        if (value == 0) ResetHash();
        else _broken = true;
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        inner.Write(buffer, offset, count);
        TrackWrite(buffer.AsSpan(offset, count));
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        inner.Write(buffer);
        TrackWrite(buffer);
    }

    public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        await inner.WriteAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
        TrackWrite(buffer.AsSpan(offset, count));
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        TrackWrite(buffer.Span);
    }

    private void TrackWrite(ReadOnlySpan<byte> data)
    {
        if (_broken) return;
        _hash.AppendData(data);
        BytesWritten += data.Length;
        _expectedPosition += data.Length;
    }

    private void ResetHash()
    {
        _hash.Dispose();
        _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        BytesWritten = 0;
        _expectedPosition = 0;
        _broken = false;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _hash.Dispose();
        base.Dispose(disposing);
    }
}
