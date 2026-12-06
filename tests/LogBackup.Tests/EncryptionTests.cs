using System.Security.Cryptography;
using LogBackup.Core.Abstractions;
using LogBackup.Core.Encryption;

namespace LogBackup.Tests;

public class EncryptionTests
{
    private const string KeyId = "enc-test-key";

    private static AesGcmEncryptionEngine CreateEngine()
    {
        Environment.SetEnvironmentVariable("LOGBACKUP_KEY_ENC_TEST_KEY", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        return new AesGcmEncryptionEngine(new LogBackup.Infrastructure.KeyStore.EnvironmentKeyProvider());
    }

    private static async Task<(byte[] Cipher, EncryptionResult Result)> EncryptAsync(AesGcmEncryptionEngine engine, byte[] plaintext)
    {
        using var cipherStream = new MemoryStream();
        var result = await engine.EncryptAsync(new MemoryStream(plaintext), cipherStream, KeyId);
        return (cipherStream.ToArray(), result);
    }

    private static async Task<byte[]> DecryptAsync(AesGcmEncryptionEngine engine, byte[] cipher, string nonce)
    {
        using var plainOut = new MemoryStream();
        await engine.DecryptAsync(new MemoryStream(cipher), plainOut, KeyId, nonce);
        return plainOut.ToArray();
    }

    [Fact]
    public async Task RoundTripsPlaintext()
    {
        var engine = CreateEngine();
        var plaintext = "the quick brown fox jumps over the lazy dog"u8.ToArray();
        var (cipher, result) = await EncryptAsync(engine, plaintext);
        Assert.Equal(plaintext, await DecryptAsync(engine, cipher, result.NonceBase64));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(65535)]
    [InlineData(65536)]      // exactly one full chunk: must be sealed as the final chunk
    [InlineData(65537)]
    [InlineData(65536 * 3)]  // exact multiple of the chunk size
    [InlineData(1_000_003)]
    public async Task RoundTripsAcrossChunkBoundaries(int size)
    {
        var engine = CreateEngine();
        var plaintext = RandomNumberGenerator.GetBytes(size);
        var (cipher, result) = await EncryptAsync(engine, plaintext);
        Assert.Equal(plaintext, await DecryptAsync(engine, cipher, result.NonceBase64));
    }

    [Fact]
    public async Task CorruptedCiphertextFailsAuthentication()
    {
        var engine = CreateEngine();
        var (cipher, result) = await EncryptAsync(engine, "sensitive log data"u8.ToArray());
        cipher[^1] ^= 0xFF; // flip a tag byte

        await Assert.ThrowsAsync<AuthenticationTagMismatchException>(() => DecryptAsync(engine, cipher, result.NonceBase64));
    }

    [Fact]
    public async Task CorruptedHeaderFailsAuthentication()
    {
        var engine = CreateEngine();
        var (cipher, result) = await EncryptAsync(engine, "sensitive log data"u8.ToArray());
        cipher[0] ^= 0xFF;

        await Assert.ThrowsAsync<AuthenticationTagMismatchException>(() => DecryptAsync(engine, cipher, result.NonceBase64));
    }

    [Fact]
    public async Task WrongNonceFailsAuthentication()
    {
        var engine = CreateEngine();
        var (cipher, _) = await EncryptAsync(engine, "sensitive log data"u8.ToArray());
        var wrong = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

        await Assert.ThrowsAsync<AuthenticationTagMismatchException>(() => DecryptAsync(engine, cipher, wrong));
    }

    [Fact]
    public async Task TruncationAtChunkBoundaryIsDetected()
    {
        var engine = CreateEngine();
        var (cipher, result) = await EncryptAsync(engine, RandomNumberGenerator.GetBytes(65536 * 3 + 10));

        // header(40) + 2 full records of (65536+16): drop everything after the second chunk.
        var truncated = cipher[..(40 + 2 * (65536 + 16))];
        await Assert.ThrowsAsync<AuthenticationTagMismatchException>(() => DecryptAsync(engine, truncated, result.NonceBase64));
    }

    [Fact]
    public async Task ReorderedChunksAreDetected()
    {
        var engine = CreateEngine();
        var (cipher, result) = await EncryptAsync(engine, RandomNumberGenerator.GetBytes(65536 * 3 + 10));

        const int rec = 65536 + 16;
        var swapped = (byte[])cipher.Clone();
        Array.Copy(cipher, 40 + rec, swapped, 40, rec);
        Array.Copy(cipher, 40, swapped, 40 + rec, rec);
        await Assert.ThrowsAsync<AuthenticationTagMismatchException>(() => DecryptAsync(engine, swapped, result.NonceBase64));
    }

    [Fact]
    public async Task AppendedGarbageIsDetected()
    {
        var engine = CreateEngine();
        var (cipher, result) = await EncryptAsync(engine, "abc"u8.ToArray());
        var extended = cipher.Concat(new byte[] { 1, 2, 3 }).ToArray();
        await Assert.ThrowsAsync<AuthenticationTagMismatchException>(() => DecryptAsync(engine, extended, result.NonceBase64));
    }

    [Fact]
    public async Task EachEncryptionUsesAFreshSaltAndCiphertext()
    {
        var engine = CreateEngine();
        var (c1, r1) = await EncryptAsync(engine, "a"u8.ToArray());
        var (c2, r2) = await EncryptAsync(engine, "a"u8.ToArray());

        Assert.NotEqual(r1.NonceBase64, r2.NonceBase64);
        Assert.NotEqual(c1, c2);
    }

    [Fact]
    public async Task LegacySingleShotBackupsRemainDecryptable()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        Environment.SetEnvironmentVariable("LOGBACKUP_KEY_ENC_TEST_KEY", Convert.ToBase64String(key));
        var engine = new AesGcmEncryptionEngine(new LogBackup.Infrastructure.KeyStore.EnvironmentKeyProvider());

        // Reproduce the v1 on-disk format: [ciphertext][16-byte tag], nonce kept in metadata.
        var plaintext = "legacy backup payload"u8.ToArray();
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plaintext.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(key, 16)) aes.Encrypt(nonce, plaintext, cipher, tag);

        await using var plain = await engine.OpenDecryptingStreamAsync(
            new MemoryStream(cipher.Concat(tag).ToArray()), KeyId, Convert.ToBase64String(nonce), AesGcmEncryptionEngine.LegacyAlgorithm);
        using var ms = new MemoryStream();
        await plain.CopyToAsync(ms);
        Assert.Equal(plaintext, ms.ToArray());
    }
}
