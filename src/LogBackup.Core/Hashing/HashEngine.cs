using System.Security.Cryptography;
using LogBackup.Core.Abstractions;

namespace LogBackup.Core.Hashing;

/// <summary>Supports SHA-256 (default), SHA-512, and SHA3-256. Never MD5 or SHA-1.</summary>
public sealed class HashEngine : IHashEngine
{
    private const int BufferSize = 128 * 1024;

    public string Algorithm { get; }

    private readonly HashAlgorithmName _name;

    public HashEngine(string algorithm = "SHA-256")
    {
        Algorithm = Normalize(algorithm);
        _name = Algorithm switch
        {
            "SHA-256" => HashAlgorithmName.SHA256,
            "SHA-512" => HashAlgorithmName.SHA512,
            _ => HashAlgorithmName.SHA3_256,
        };
    }

    private static string Normalize(string algorithm)
    {
        var normalized = algorithm.Trim().ToUpperInvariant();
        return normalized switch
        {
            "SHA-256" or "SHA256" => "SHA-256",
            "SHA-512" or "SHA512" => "SHA-512",
            "SHA-3-256" or "SHA3-256" or "SHA3256" => "SHA3-256",
            _ => throw new NotSupportedException(
                $"Hash algorithm '{algorithm}' is not supported. Use SHA-256, SHA-512, or SHA3-256. MD5/SHA-1 are forbidden."),
        };
    }

    public IHashAccumulator CreateAccumulator()
    {
        if (_name == HashAlgorithmName.SHA3_256 && !SHA3_256.IsSupported)
        {
            throw new NotSupportedException("SHA3-256 is not supported on this platform.");
        }
        return new Accumulator(IncrementalHash.CreateHash(_name));
    }

    public async Task<string> ComputeHashAsync(Stream content, CancellationToken ct = default)
    {
        using var acc = CreateAccumulator();
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            int read;
            while ((read = await content.ReadAsync(buffer.AsMemory(0, BufferSize), ct)) > 0)
            {
                acc.Append(buffer.AsSpan(0, read));
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
        return acc.Finish();
    }

    private sealed class Accumulator : IHashAccumulator
    {
        private readonly IncrementalHash _hash;
        public Accumulator(IncrementalHash hash) => _hash = hash;
        public void Append(ReadOnlySpan<byte> data) => _hash.AppendData(data);
        public string Finish() => Convert.ToHexString(_hash.GetHashAndReset()).ToLowerInvariant();
        public void Dispose() => _hash.Dispose();
    }
}
