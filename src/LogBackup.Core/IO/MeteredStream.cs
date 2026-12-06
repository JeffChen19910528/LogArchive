using LogBackup.Core.Abstractions;

namespace LogBackup.Core.IO;

/// <summary>
/// Pass-through stream that counts the bytes flowing through it and optionally feeds them to a
/// hash accumulator. Lets size/hash be computed in the same pass as the I/O, with no extra read.
/// </summary>
public sealed class MeteredStream : Stream
{
    private readonly Stream _inner;
    private readonly IHashAccumulator? _hash;
    private readonly bool _leaveOpen;

    public long BytesProcessed { get; private set; }

    public MeteredStream(Stream inner, IHashAccumulator? hash = null, bool leaveOpen = false)
    {
        _inner = inner;
        _hash = hash;
        _leaveOpen = leaveOpen;
    }

    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => _inner.CanWrite;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => _inner.Flush();
    public override Task FlushAsync(CancellationToken ct) => _inner.FlushAsync(ct);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
    {
        var n = _inner.Read(buffer, offset, count);
        Observe(buffer.AsSpan(offset, n));
        return n;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        var n = await _inner.ReadAsync(buffer, ct);
        Observe(buffer.Span[..n]);
        return n;
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        Observe(buffer.AsSpan(offset, count));
        _inner.Write(buffer, offset, count);
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        Observe(buffer.Span);
        return _inner.WriteAsync(buffer, ct);
    }

    private void Observe(ReadOnlySpan<byte> data)
    {
        BytesProcessed += data.Length;
        _hash?.Append(data);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_leaveOpen) _inner.Dispose();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!_leaveOpen) await _inner.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}
