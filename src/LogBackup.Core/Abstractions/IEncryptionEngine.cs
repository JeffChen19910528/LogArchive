namespace LogBackup.Core.Abstractions;

public sealed record EncryptionResult(string Algorithm, string KeyId, string NonceBase64);

/// <summary>
/// Authenticated encryption only (AES-256-GCM / ChaCha20-Poly1305). Never MD5/SHA-1/ECB/custom ciphers.
/// </summary>
public interface IEncryptionEngine
{
    /// <summary>Algorithm identifier written into new backups' metadata.</summary>
    string Algorithm { get; }

    /// <summary>
    /// Returns a write-only stream that encrypts everything written to it into <paramref name="ciphertextOutput"/>
    /// in constant memory. Disposing it writes the final authenticated chunk, so it MUST be disposed
    /// (before the output) for the artifact to be decryptable.
    /// </summary>
    Task<(Stream Sink, EncryptionResult Result)> CreateEncryptingStreamAsync(Stream ciphertextOutput, string keyId, CancellationToken ct = default);

    /// <summary>
    /// Returns a read-only stream of plaintext. <paramref name="algorithm"/> is the value recorded in
    /// the backup metadata (null = current format). Chunks are authenticated before they are released;
    /// truncation or tampering surfaces as <see cref="System.Security.Cryptography.AuthenticationTagMismatchException"/>.
    /// </summary>
    Task<Stream> OpenDecryptingStreamAsync(Stream ciphertext, string keyId, string nonceBase64, string? algorithm = null, CancellationToken ct = default);

    Task<EncryptionResult> EncryptAsync(Stream plaintext, Stream ciphertextOutput, string keyId, CancellationToken ct = default);

    Task DecryptAsync(Stream ciphertext, Stream plaintextOutput, string keyId, string nonceBase64, CancellationToken ct = default);
}
