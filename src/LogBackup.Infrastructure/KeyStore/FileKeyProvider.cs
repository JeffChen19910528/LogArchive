using System.Runtime.InteropServices;
using System.Security.Cryptography;
using LogBackup.Core.Abstractions;
using LogBackup.Core.Exceptions;

namespace LogBackup.Infrastructure.KeyStore;

/// <summary>
/// Production-style key provider. Keys are generated on first use and persisted under the
/// user's local application-data directory:
///   Windows: encrypted at rest with DPAPI (CurrentUser scope).
///   Linux/macOS: stored as a key file readable only by its owner. The file is CREATED with mode
///            0600 (never world-readable, even momentarily) inside a 0700 directory. True Secret
///            Service / Keychain integration remains a documented follow-up (Skill.md section 8).
/// Creation is race-safe: the key is written to a private temp file and published with an atomic
/// no-overwrite move, so two processes starting at once cannot end up with different keys.
/// Never stores the key in source control, in application logs, or in backup metadata.
/// </summary>
public sealed class FileKeyProvider : IKeyProvider
{
    private readonly string _keyDirectory;

    public FileKeyProvider(string? keyDirectory = null)
    {
        _keyDirectory = keyDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LogBackup", "keys");

        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(_keyDirectory);
        }
        else
        {
            Directory.CreateDirectory(_keyDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    public async Task<byte[]> GetExistingKeyAsync(string keyId, CancellationToken ct = default)
    {
        var path = GetKeyFilePath(keyId);
        if (!File.Exists(path))
        {
            throw new KeyNotConfiguredException($"Encryption key '{keyId}' does not exist at {path}. It is created on the first backup; restoring on another machine requires copying the key or setting LOGBACKUP_KEY_*.");
        }
        return await ReadAsync(keyId, path, ct);
    }

    public async Task<byte[]> GetOrCreateKeyAsync(string keyId, CancellationToken ct = default)
    {
        var path = GetKeyFilePath(keyId);

        try
        {
            if (File.Exists(path))
            {
                return await ReadAsync(keyId, path, ct);
            }

            var key = RandomNumberGenerator.GetBytes(32);
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await WritePrivateFileAsync(tmp, Protect(key), ct);
                File.Move(tmp, path, overwrite: false);
                return key;
            }
            catch (IOException) when (File.Exists(path))
            {
                // Lost the creation race: use the winner's key.
                CryptographicOperations.ZeroMemory(key);
                return await ReadAsync(keyId, path, ct);
            }
            finally
            {
                try { File.Delete(tmp); } catch { /* best effort */ }
            }
        }
        catch (Exception ex) when (ex is not KeyAccessException)
        {
            throw new KeyAccessException($"Failed to access encryption key '{keyId}' at {path}.", ex);
        }
    }

    private static async Task<byte[]> ReadAsync(string keyId, string path, CancellationToken ct)
    {
        try
        {
            var key = Unprotect(await File.ReadAllBytesAsync(path, ct));
            if (key.Length != 32)
            {
                throw new KeyAccessException($"Stored key '{keyId}' at {path} is corrupt (expected 32 bytes, got {key.Length}).");
            }
            return key;
        }
        catch (Exception ex) when (ex is not KeyAccessException)
        {
            throw new KeyAccessException($"Failed to access encryption key '{keyId}' at {path}.", ex);
        }
    }

    private static async Task WritePrivateFileAsync(string path, byte[] contents, CancellationToken ct)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite; // 0600 at creation time, not chmod afterwards
        }
        await using var fs = new FileStream(path, options);
        await fs.WriteAsync(contents, ct);
        await fs.FlushAsync(ct);
    }

    private string GetKeyFilePath(string keyId)
    {
        var sanitized = new string(keyId.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());
        return Path.Combine(_keyDirectory, $"{sanitized}.key");
    }

    private static byte[] Protect(byte[] key)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return ProtectedData.Protect(key, optionalEntropy: null, DataProtectionScope.CurrentUser);
        }
        return key;
    }

    private static byte[] Unprotect(byte[] stored)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return ProtectedData.Unprotect(stored, optionalEntropy: null, DataProtectionScope.CurrentUser);
        }
        return stored;
    }
}
