using System.Security.Cryptography;
using LogBackup.Core.Abstractions;
using LogBackup.Core.Exceptions;

namespace LogBackup.Core.Encryption;

/// <summary>
/// AES-256-GCM authenticated encryption. New backups use the chunked streaming format
/// ("AES-256-GCM-CHUNKED", see <see cref="ChunkedFormat"/>): constant memory, per-chunk
/// authentication, truncation/reordering detection. Backups written by earlier versions
/// ("AES-256-GCM", single-shot, nonce in metadata) remain restorable.
/// </summary>
public sealed class AesGcmEncryptionEngine : IEncryptionEngine
{
    public const string CurrentAlgorithm = "AES-256-GCM-CHUNKED";
    public const string LegacyAlgorithm = "AES-256-GCM";

    public string Algorithm => CurrentAlgorithm;

    private readonly IKeyProvider _keyProvider;

    public AesGcmEncryptionEngine(IKeyProvider keyProvider)
    {
        _keyProvider = keyProvider;
    }

    public async Task<(Stream Sink, EncryptionResult Result)> CreateEncryptingStreamAsync(Stream ciphertextOutput, string keyId, CancellationToken ct = default)
    {
        var key = await _keyProvider.GetOrCreateKeyAsync(keyId, ct);
        try
        {
            var salt = RandomNumberGenerator.GetBytes(ChunkedFormat.SaltSize);
            var sink = new ChunkedEncryptStream(ciphertextOutput, key, salt);
            return (sink, new EncryptionResult(Algorithm, keyId, Convert.ToBase64String(salt)));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public async Task<Stream> OpenDecryptingStreamAsync(Stream ciphertext, string keyId, string nonceBase64, string? algorithm = null, CancellationToken ct = default)
    {
        var key = await _keyProvider.GetExistingKeyAsync(keyId, ct);
        try
        {
            switch (algorithm ?? CurrentAlgorithm)
            {
                case CurrentAlgorithm:
                    return await ChunkedDecryptStream.OpenAsync(ciphertext, key, nonceBase64, ct);

                case LegacyAlgorithm:
                    // Legacy artifacts are one big GCM message: it cannot be authenticated without
                    // holding it all, so this path is inherently in-memory.
                    using (var ms = new MemoryStream())
                    {
                        await ciphertext.CopyToAsync(ms, ct);
                        return new MemoryStream(DecryptLegacy(key, Convert.FromBase64String(nonceBase64), ms.ToArray()));
                    }

                default:
                    throw new LogBackupException($"Unsupported encryption algorithm in backup metadata: '{algorithm}'.");
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public async Task<EncryptionResult> EncryptAsync(Stream plaintext, Stream ciphertextOutput, string keyId, CancellationToken ct = default)
    {
        var (sink, result) = await CreateEncryptingStreamAsync(ciphertextOutput, keyId, ct);
        await using (sink)
        {
            await plaintext.CopyToAsync(sink, 81920, ct);
        }
        return result;
    }

    public async Task DecryptAsync(Stream ciphertext, Stream plaintextOutput, string keyId, string nonceBase64, CancellationToken ct = default)
    {
        await using var plain = await OpenDecryptingStreamAsync(ciphertext, keyId, nonceBase64, null, ct);
        await plain.CopyToAsync(plaintextOutput, 81920, ct);
    }

    private static byte[] DecryptLegacy(byte[] key, byte[] nonce, byte[] combined)
    {
        var tagSize = AesGcm.TagByteSizes.MaxSize;
        if (combined.Length < tagSize)
        {
            throw new AuthenticationTagMismatchException();
        }

        var cipherLen = combined.Length - tagSize;
        var plaintext = new byte[cipherLen];
        using var aesGcm = new AesGcm(key, tagSize);
        aesGcm.Decrypt(nonce, combined.AsSpan(0, cipherLen), combined.AsSpan(cipherLen, tagSize), plaintext);
        return plaintext;
    }
}
