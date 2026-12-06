using System.Security.Cryptography;
using LogBackup.Core.Abstractions;
using LogBackup.Core.Exceptions;
using LogBackup.Core.IO;
using LogBackup.Core.Models;

namespace LogBackup.Core.Restoration;

public sealed class RestoreOptions
{
    public required string BackupId { get; init; }
    public string? OutputDirectory { get; init; }
    public bool Overwrite { get; init; }
    public bool Force { get; init; }
}

public sealed class RestoreResult
{
    public required BackupMetadata Metadata { get; init; }
    public required string RestoreDirectory { get; init; }
    public required int FilesRestored { get; init; }
    public required bool IntegrityPassed { get; init; }
}

/// <summary>
/// Orchestrates one restore run: verify hash -> decrypt -> extract (tar+gzip, via
/// <see cref="TarGzExtractor"/>). The stored hash is verified before any attempt at
/// decryption and is only ever used as an integrity check - it is never used to reconstruct
/// plaintext.
/// </summary>
public sealed class RestoreEngine
{
    private readonly IEncryptionEngine _encryptionEngine;
    private readonly IHashEngine _hashEngine;
    private readonly IStorageProvider _storage;
    private readonly IMetadataStore _metadataStore;
    private readonly IAuditLogger _audit;
    private readonly string _defaultRestoreDirectory;

    public RestoreEngine(
        IEncryptionEngine encryptionEngine,
        IHashEngine hashEngine,
        IStorageProvider storage,
        IMetadataStore metadataStore,
        IAuditLogger audit,
        string defaultRestoreDirectory)
    {
        _encryptionEngine = encryptionEngine;
        _hashEngine = hashEngine;
        _storage = storage;
        _metadataStore = metadataStore;
        _audit = audit;
        _defaultRestoreDirectory = defaultRestoreDirectory;
    }

    public async Task<RestoreResult> RestoreAsync(RestoreOptions options, CancellationToken ct = default)
    {
        var metadata = await _metadataStore.GetAsync(options.BackupId, ct)
            ?? throw new BackupNotFoundException(options.BackupId);

        await _audit.RecordAsync(new AuditRecord
        {
            Event = AuditEventType.RestoreStarted,
            BackupId = options.BackupId,
            Result = "in_progress",
        }, ct);

        try
        {
            if (!await _storage.ExistsAsync(metadata.ArtifactFileName, ct))
            {
                throw new LogBackupException($"Backup artifact is missing on disk: {metadata.ArtifactFileName}");
            }

            var integrityPassed = await VerifyIntegrityAsync(metadata, options, ct);

            var restoreRoot = options.OutputDirectory ?? Path.Combine(_defaultRestoreDirectory, options.BackupId);
            Directory.CreateDirectory(restoreRoot);

            var filesRestored = await DecryptAndExtractAsync(metadata, restoreRoot, options.Overwrite, ct);

            await _audit.RecordAsync(new AuditRecord
            {
                Event = AuditEventType.RestoreCompleted,
                BackupId = options.BackupId,
                Destination = restoreRoot,
                Result = "success",
            }, ct);

            return new RestoreResult
            {
                Metadata = metadata,
                RestoreDirectory = restoreRoot,
                FilesRestored = filesRestored,
                IntegrityPassed = integrityPassed,
            };
        }
        catch (Exception ex)
        {
            try
            {
                await _audit.RecordAsync(new AuditRecord
                {
                    Event = AuditEventType.RestoreFailed,
                    BackupId = options.BackupId,
                    Result = "failure",
                    Detail = ex.Message,
                });
            }
            catch { /* never mask the original failure */ }

            if (ex is LogBackupException or OperationCanceledException) throw;
            throw new LogBackupException($"Restore failed: {ex.Message}", ex);
        }
    }

    /// <summary>Hash-verifies the stored artifact and blocks the restore on a mismatch unless the caller passed --force (which is always audited).</summary>
    private async Task<bool> VerifyIntegrityAsync(BackupMetadata metadata, RestoreOptions options, CancellationToken ct)
    {
        string actualHash;
        await using (var artifactStream = await _storage.OpenReadAsync(metadata.ArtifactFileName, ct))
        {
            actualHash = await _hashEngine.ComputeHashAsync(artifactStream, ct);
        }

        var integrityPassed = actualHash == metadata.Hash;

        await _audit.RecordAsync(new AuditRecord
        {
            Event = integrityPassed ? AuditEventType.HashVerificationSuccess : AuditEventType.HashVerificationFailed,
            BackupId = options.BackupId,
            Result = integrityPassed ? "success" : "failure",
        }, ct);

        if (!integrityPassed && !options.Force)
        {
            throw new IntegrityVerificationException(
                $"Integrity check failed for backup {options.BackupId}. Expected {metadata.Hash}, got {actualHash}. Restore blocked. Use --force to override (audited).");
        }

        if (!integrityPassed && options.Force)
        {
            await _audit.RecordAsync(new AuditRecord
            {
                Event = AuditEventType.RestoreForced,
                BackupId = options.BackupId,
                Result = "override",
                Detail = $"Integrity check FAILED but restore was forced. Expected {metadata.Hash}, got {actualHash}.",
            }, ct);
        }

        return integrityPassed;
    }

    /// <summary>
    /// Streams artifact -> decrypt -> gunzip -> untar with constant memory. Each encrypted chunk is
    /// authenticated before its plaintext is released; the extractor additionally caps the output
    /// at the size recorded in the metadata (plus slack) and removes partial output on failure.
    /// </summary>
    private async Task<int> DecryptAndExtractAsync(BackupMetadata metadata, string restoreRoot, bool overwrite, CancellationToken ct)
    {
        const long slack = 64L * 1024 * 1024;
        var cap = metadata.OriginalSize > 0 ? metadata.OriginalSize + metadata.OriginalSize / 10 + slack : TarGzExtractor.DefaultMaxTotalBytes;

        try
        {
            await using var artifactStream = await _storage.OpenReadAsync(metadata.ArtifactFileName, ct);
            await using var plaintext = await _encryptionEngine.OpenDecryptingStreamAsync(
                artifactStream, metadata.KeyId, metadata.Nonce, metadata.EncryptionAlgorithm, ct);
            return await TarGzExtractor.ExtractAsync(plaintext, restoreRoot, overwrite, ct, maxTotalBytes: cap);
        }
        catch (Exception ex) when (ex is CryptographicException or InvalidDataException or FormatException or ArgumentException)
        {
            throw new DecryptionFailedException($"Failed to decrypt backup {metadata.BackupId}. Wrong key or corrupted ciphertext.", ex);
        }
    }
}
