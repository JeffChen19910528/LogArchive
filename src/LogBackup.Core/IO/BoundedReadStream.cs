using LogBackup.Core.Abstractions;

namespace LogBackup.Core.IO;

/// <summary>
/// Read-only view of exactly <c>length</c> bytes of an inner stream, with the length fixed up
/// front. A live log can grow while it is being backed up; tar needs the size in the header
/// before the data, so we snapshot the size and never read past it. If the file shrinks below
/// the snapshot (truncation / rotation) we fail loudly instead of silently padding.
/// Optionally hashes the bytes as they are read.
/// </summary>
public sealed class BoundedReadStream : Stream
{
    private readonly Stream _inner;
    private readonly long _length;
    private readonly IHashAccumulator? _hash;
    private long _position;

    public BoundedReadStream(Stream inner, long length, IHashAccumulator? hash = null)
    {
        _inner = inner;
        _length = length;
        _hash = hash;
    }

    public override bool CanRead => true;
    // TarWriter insists on a "seekable" data stream when the archive itself is not seekable (it needs
    // Length and Position up-front). We are not truly seekable: only no-op seeks to the current
    // position are accepted, so the hash (computed while reading) can never be fed bytes twice.
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length;
    public override long Position
    {
        get => _position;
        set { if (value != _position) throw new NotSupportedException("Stream only supports sequential reads."); }
    }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin)
    {
        var target = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => _position + offset, _ => _length + offset };
        if (target != _position) throw new NotSupportedException("Stream only supports sequential reads.");
        return _position;
    }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
        => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        var remaining = _length - _position;
        if (remaining <= 0) return 0;

        var n = await _inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, remaining)], ct);
        if (n == 0)
        {
            throw new IOException($"Source file shrank while being read ({_position} of {_length} bytes).");
        }
        _position += n;
        _hash?.Append(buffer.Span[..n]);
        return n;
    }
}
