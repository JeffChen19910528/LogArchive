namespace LogBackup.Core.Abstractions;

/// <summary>Incremental hashing so large inputs can be hashed while they stream past, without buffering.</summary>
public interface IHashAccumulator : IDisposable
{
    void Append(ReadOnlySpan<byte> data);

    /// <summary>Returns the lowercase hex digest. Call once, after the last <see cref="Append"/>.</summary>
    string Finish();
}

/// <summary>
/// Cryptographic hashing for integrity verification only. A hash is one-way and MUST NEVER
/// be used to reconstruct plaintext or as an encryption mechanism.
/// </summary>
public interface IHashEngine
{
    string Algorithm { get; }

    Task<string> ComputeHashAsync(Stream content, CancellationToken ct = default);

    IHashAccumulator CreateAccumulator();
}
