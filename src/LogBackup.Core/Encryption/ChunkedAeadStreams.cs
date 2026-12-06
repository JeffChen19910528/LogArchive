using System.Buffers.Binary;
using System.Security.Cryptography;

namespace LogBackup.Core.Encryption;

/// <summary>
/// On-disk format "AES-256-GCM-CHUNKED" (v2), designed for constant memory and tamper-evidence:
/// <code>
///   header : "LBK2"(4) | chunkSize u32 LE(4) | salt(32)                       = 40 bytes
///   record : AES-GCM(ciphertext of up to chunkSize bytes) | tag(16)           (repeated)
/// </code>
/// Per-file subkey = HKDF-SHA256(masterKey, salt, "LogBackup/AES-256-GCM-chunked/v2"), so the
/// nonce only has to be unique within one file: it is the 64-bit chunk counter.
/// AAD of every record = header || finalFlag, which (a) binds each chunk to this file's header,
/// (b) makes reordering/dropping chunks fail (the counter is the nonce) and (c) makes truncation
/// at a chunk boundary fail (the last record is authenticated as "final", earlier ones as "not final").
/// </summary>
internal static class ChunkedFormat
{
    public const int DefaultChunkSize = 64 * 1024;
    public const int MaxChunkSize = 16 * 1024 * 1024;
    public const int SaltSize = 32;
    public const int TagSize = 16;
    public const int HeaderSize = 4 + 4 + SaltSize;
    public static readonly byte[] Magic = "LBK2"u8.ToArray();
    private static readonly byte[] HkdfInfo = "LogBackup/AES-256-GCM-chunked/v2"u8.ToArray();

    public static byte[] DeriveSubKey(byte[] masterKey, byte[] salt)
        => HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, 32, salt, HkdfInfo);

    public static void FillNonce(Span<byte> nonce, ulong counter)
    {
        nonce.Clear();
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], counter);
    }

    public static byte[] BuildAad(byte[] header, bool final)
    {
        var aad = new byte[header.Length + 1];
        header.CopyTo(aad, 0);
        aad[^1] = final ? (byte)1 : (byte)0;
        return aad;
    }
}

internal sealed class ChunkedEncryptStream : Stream
{
    private readonly Stream _output;
    private readonly AesGcm _aes;
    private readonly byte[] _header;
    private readonly byte[] _aadMid;
    private readonly byte[] _aadFinal;
    private readonly byte[] _plain;
    private readonly byte[] _record;
    private readonly int _chunkSize;
    private int _fill;
    private ulong _counter;
    private bool _headerWritten;
    private bool _completed;

    public ChunkedEncryptStream(Stream output, byte[] masterKey, byte[] salt, int chunkSize = ChunkedFormat.DefaultChunkSize)
    {
        _output = output;
        _chunkSize = chunkSize;
        _header = new byte[ChunkedFormat.HeaderSize];
        ChunkedFormat.Magic.CopyTo(_header, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(_header.AsSpan(4), (uint)chunkSize);
        salt.CopyTo(_header, 8);
        _aadMid = ChunkedFormat.BuildAad(_header, false);
        _aadFinal = ChunkedFormat.BuildAad(_header, true);

        var subKey = ChunkedFormat.DeriveSubKey(masterKey, salt);
        try { _aes = new AesGcm(subKey, ChunkedFormat.TagSize); }
        finally { CryptographicOperations.ZeroMemory(subKey); }

        _plain = new byte[chunkSize];
        _record = new byte[chunkSize + ChunkedFormat.TagSize];
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count)
        => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_completed, this);
        while (!data.IsEmpty)
        {
            // A full buffer is only flushed once we know more data follows, so the true last
            // record can be flushed (and authenticated) as "final" in CompleteAsync.
            if (_fill == _chunkSize)
            {
                await FlushChunkAsync(final: false, ct);
            }
            var take = Math.Min(_chunkSize - _fill, data.Length);
            data.Span[..take].CopyTo(_plain.AsSpan(_fill));
            _fill += take;
            data = data[take..];
        }
    }

    public async Task CompleteAsync(CancellationToken ct = default)
    {
        if (_completed) return;
        await FlushChunkAsync(final: true, ct);
        _completed = true;
        await _output.FlushAsync(ct);
    }

    // Span locals cannot live across an await in C# 12, so the AES call is isolated in a sync helper.
    private void Seal(bool final)
    {
        Span<byte> nonce = stackalloc byte[12];
        ChunkedFormat.FillNonce(nonce, _counter);
        _aes.Encrypt(nonce, _plain.AsSpan(0, _fill), _record.AsSpan(0, _fill), _record.AsSpan(_fill, ChunkedFormat.TagSize), final ? _aadFinal : _aadMid);
    }

    private async Task FlushChunkAsync(bool final, CancellationToken ct)
    {
        if (!_headerWritten)
        {
            await _output.WriteAsync(_header, ct);
            _headerWritten = true;
        }

        Seal(final);
        await _output.WriteAsync(_record.AsMemory(0, _fill + ChunkedFormat.TagSize), ct);

        _counter++;
        _fill = 0;
    }

    private bool _disposed;

    /// <summary>Seals the artifact (final authenticated chunk) and releases the cipher. Idempotent.</summary>
    private async ValueTask DisposeCoreAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (!_completed) await CompleteAsync();
        }
        finally
        {
            _aes.Dispose();
        }
    }

    public override async ValueTask DisposeAsync()
    {
        await DisposeCoreAsync();
        GC.SuppressFinalize(this);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) DisposeCoreAsync().AsTask().GetAwaiter().GetResult();
        base.Dispose(disposing);
    }
}

internal sealed class ChunkedDecryptStream : Stream
{
    private readonly Stream _input;
    private readonly AesGcm _aes;
    private readonly byte[] _aadMid;
    private readonly byte[] _aadFinal;
    private readonly int _recordSize;
    private byte[] _pending;
    private byte[] _spare;
    private int _pendingLen;
    private readonly byte[] _plain;
    private int _plainLen;
    private int _plainPos;
    private ulong _counter;
    private bool _sawFinal;

    private ChunkedDecryptStream(Stream input, AesGcm aes, byte[] header, int chunkSize)
    {
        _input = input;
        _aes = aes;
        _aadMid = ChunkedFormat.BuildAad(header, false);
        _aadFinal = ChunkedFormat.BuildAad(header, true);
        _recordSize = chunkSize + ChunkedFormat.TagSize;
        _pending = new byte[_recordSize];
        _spare = new byte[_recordSize];
        _plain = new byte[chunkSize];
    }

    /// <param name="expectedSaltBase64">The salt recorded in backup metadata; a mismatch means artifact and metadata do not belong together.</param>
    public static async Task<ChunkedDecryptStream> OpenAsync(Stream input, byte[] masterKey, string expectedSaltBase64, CancellationToken ct)
    {
        var header = new byte[ChunkedFormat.HeaderSize];
        if (await ReadFullAsync(input, header, ct) != header.Length || !header.AsSpan(0, 4).SequenceEqual(ChunkedFormat.Magic))
        {
            throw new AuthenticationTagMismatchException();
        }

        var chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
        if (chunkSize is < 1024 or > ChunkedFormat.MaxChunkSize)
        {
            throw new AuthenticationTagMismatchException();
        }

        var salt = header.AsSpan(8, ChunkedFormat.SaltSize).ToArray();
        if (!string.Equals(Convert.ToBase64String(salt), expectedSaltBase64, StringComparison.Ordinal))
        {
            throw new AuthenticationTagMismatchException();
        }

        var subKey = ChunkedFormat.DeriveSubKey(masterKey, salt);
        AesGcm aes;
        try { aes = new AesGcm(subKey, ChunkedFormat.TagSize); }
        finally { CryptographicOperations.ZeroMemory(subKey); }

        var stream = new ChunkedDecryptStream(input, aes, header, (int)chunkSize);
        stream._pendingLen = await ReadFullAsync(input, stream._pending, ct);
        return stream;
    }

    private static async Task<int> ReadFullAsync(Stream s, byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await s.ReadAsync(buffer.AsMemory(total), ct);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
        => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct = default)
    {
        if (destination.IsEmpty) return 0;
        while (_plainPos == _plainLen)
        {
            if (_sawFinal) return 0;
            await NextChunkAsync(ct);
        }
        var n = Math.Min(destination.Length, _plainLen - _plainPos);
        _plain.AsMemory(_plainPos, n).CopyTo(destination);
        _plainPos += n;
        return n;
    }

    private void Open(byte[] record, int cipherLen, bool final)
    {
        Span<byte> nonce = stackalloc byte[12];
        ChunkedFormat.FillNonce(nonce, _counter);
        _aes.Decrypt(nonce, record.AsSpan(0, cipherLen), record.AsSpan(cipherLen, ChunkedFormat.TagSize),
            _plain.AsSpan(0, cipherLen), final ? _aadFinal : _aadMid);
    }

    private async Task NextChunkAsync(CancellationToken ct)
    {
        // No record left but the final one was never seen => the artifact was truncated.
        if (_pendingLen < ChunkedFormat.TagSize) throw new AuthenticationTagMismatchException();

        var current = _pending;
        var currentLen = _pendingLen;
        (_pending, _spare) = (_spare, current);
        _pendingLen = await ReadFullAsync(_input, _pending, ct);
        var final = _pendingLen == 0;

        var cipherLen = currentLen - ChunkedFormat.TagSize;
        Open(current, cipherLen, final);

        _counter++;
        _plainLen = cipherLen;
        _plainPos = 0;
        _sawFinal = final;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _aes.Dispose();
        base.Dispose(disposing);
    }
}
