using System.Runtime.InteropServices;
using System.Security.Cryptography;
using LogBackup.Core.Abstractions;
using LogBackup.Core.Exceptions;
using LogBackup.Core.IO;
using LogBackup.Core.Models;

namespace LogBackup.Core.Backup;

public enum BackupMode
{
    Full,
    Incremental,
}

public sealed class BackupResult
{
    public required BackupMetadata Metadata { get; init; }
    public required IReadOnlyList<string> SkippedFiles { get; init; }
}

/// <summary>
/// Orchestrates one backup run as a single streaming pass:
/// <c>file -> tar -> gzip -> AEAD encrypt -> (hash + size meter) -> temp artifact</c>,
/// followed by an independent re-read/re-hash of the temp artifact and an atomic rename.
/// Memory use is bounded by the largest "small" file (<see cref="InMemoryFileLimit"/>) plus fixed buffers,
/// not by the size of the backup. Atomic-write/verify contract: Skill.md §28.
/// </summary>
public sealed class BackupEngine
{
    /// <summary>Files up to this size are read whole (robust retry/skip semantics); larger ones are streamed.</summary>
    public const long InMemoryFileLimit = 8 * 1024 * 1024;

    private readonly IEncryptionEngine _encryptionEngine;
    private readonly IHashEngine _hashEngine;
    private readonly IStorageProvider _storage;
    private readonly IMetadataStore _metadataStore;
    private readonly IAuditLogger _audit;

    public BackupEngine(
        IEncryptionEngine encryptionEngine,
        IHashEngine hashEngine,
        IStorageProvider storage,
        IMetadataStore metadataStore,
        IAuditLogger audit)
    {
        _encryptionEngine = encryptionEngine;
        _hashEngine = hashEngine;
        _storage = storage;
        _metadataStore = metadataStore;
        _audit = audit;
    }

    public async Task<BackupResult> CreateBackupAsync(
        BackupSourceConfig source,
        string keyId,
        BackupMode mode,
        CancellationToken ct = default)
    {
        var backupId = GenerateBackupId();
        var now = DateTimeOffset.UtcNow;

        await _audit.RecordAsync(new AuditRecord
        {
            Event = AuditEventType.BackupStarted,
            BackupId = backupId,
            Source = source.Path,
            Result = "in_progress",
        }, ct);

        var artifactName = $"backup_{backupId}.tar.gz.enc";
        var datedDir = $"{now:yyyy}/{now:MM}/{now:dd}";
        var tmpRelativePath = $"{datedDir}/{artifactName}.tmp";
        var finalRelativePath = $"{datedDir}/{artifactName}";
        var tmpCreated = false;

        try
        {
            var sourceRoot = Path.GetFullPath(source.Path);
            if (!Directory.Exists(sourceRoot))
            {
                throw new LogBackupException($"Source directory does not exist: {sourceRoot}");
            }

            var baseline = mode == BackupMode.Incremental
                ? await _metadataStore.GetIncrementalBaselineAsync(sourceRoot, ct)
                : null;

            var discovered = LogFileDiscovery.DiscoverFiles(sourceRoot, source);

            var fileEntries = new List<BackupFileEntry>();
            var skipped = new List<string>();
            long originalSize = 0;

            // ---- single streaming pass: files -> tar -> gzip -> encrypt -> hash/meter -> tmp artifact ----
            using var artifactHash = _hashEngine.CreateAccumulator();
            var rawOut = await _storage.OpenWriteAsync(tmpRelativePath, ct);
            tmpCreated = true;
            var artifactMeter = new MeteredStream(rawOut, artifactHash);
            Stream sink;
            EncryptionResult encResult;
            try
            {
                (sink, encResult) = await _encryptionEngine.CreateEncryptingStreamAsync(artifactMeter, keyId, ct);
            }
            catch
            {
                await SwallowAsync(artifactMeter.DisposeAsync().AsTask()); // release the temp file so cleanup can delete it
                throw;
            }
            var compressedMeter = new MeteredStream(sink, leaveOpen: true);
            var tar = new TarGzWriter(compressedMeter);

            try
            {
                foreach (var file in discovered)
                {
                    ct.ThrowIfCancellationRequested();
                    var relative = Path.GetRelativePath(sourceRoot, file);

                    var (entry, outcome) = await AddFileAsync(tar, file, relative, baseline, ct);
                    if (entry is null)
                    {
                        if (outcome == FileOutcome.Unreadable)
                        {
                            skipped.Add(relative);
                            await _audit.RecordAsync(new AuditRecord
                            {
                                Event = AuditEventType.BackupFailed,
                                BackupId = backupId,
                                Source = file,
                                Result = "failure",
                                Detail = "File locked, unreadable, or permission denied after retries.",
                            }, ct);
                        }
                        continue;
                    }

                    fileEntries.Add(entry);
                    originalSize += entry.OriginalSize;
                }

                await tar.DisposeAsync();        // tar trailer + gzip footer -> sink
                await sink.DisposeAsync();       // final authenticated chunk
                await artifactMeter.DisposeAsync(); // flush + close temp file
            }
            catch
            {
                await SwallowAsync(tar.DisposeAsync().AsTask());
                await SwallowAsync(sink.DisposeAsync().AsTask());
                await SwallowAsync(artifactMeter.DisposeAsync().AsTask());
                throw;
            }

            var writtenHash = artifactHash.Finish();
            var encryptedSize = artifactMeter.BytesProcessed;
            await _audit.RecordAsync(new AuditRecord { Event = AuditEventType.HashGenerated, BackupId = backupId, Result = "success" }, ct);

            // ---- independent verification: re-read what actually landed on storage ----
            string verifyHash;
            await using (var verifyStream = await _storage.OpenReadAsync(tmpRelativePath, ct))
            {
                verifyHash = await _hashEngine.ComputeHashAsync(verifyStream, ct);
            }
            var status = writtenHash == verifyHash ? BackupStatus.Verified : BackupStatus.IntegrityFailed;

            await _audit.RecordAsync(new AuditRecord
            {
                Event = status == BackupStatus.Verified ? AuditEventType.HashVerificationSuccess : AuditEventType.HashVerificationFailed,
                BackupId = backupId,
                Result = status == BackupStatus.Verified ? "success" : "failure",
            }, ct);

            // Only rename .tmp -> final artifact name once verification has actually succeeded.
            if (status == BackupStatus.Verified)
            {
                await _storage.MoveAsync(tmpRelativePath, finalRelativePath, ct);
                tmpCreated = false;
            }
            else
            {
                finalRelativePath = tmpRelativePath; // leave as .tmp so it is never treated as a valid backup
                tmpCreated = false;
            }

            var metadata = new BackupMetadata
            {
                BackupId = backupId,
                Source = sourceRoot,
                CreatedAtUtc = now,
                Platform = GetPlatformName(),
                Hostname = Environment.MachineName,
                BackupMode = mode.ToString().ToLowerInvariant(),
                FileCount = fileEntries.Count,
                OriginalSize = originalSize,
                CompressedSize = compressedMeter.BytesProcessed,
                EncryptedSize = encryptedSize,
                EncryptionAlgorithm = encResult.Algorithm,
                HashAlgorithm = _hashEngine.Algorithm,
                Hash = verifyHash,
                KeyId = encResult.KeyId,
                Nonce = encResult.NonceBase64,
                Status = status,
                ArtifactFileName = finalRelativePath,
                Files = fileEntries,
                PreviousBackupId = baseline?.LatestBackupId,
            };

            await MetadataArtifactWriter.WriteAsync(_storage, metadata, datedDir, artifactName.Replace(".tar.gz.enc", ""), ct);
            await _metadataStore.SaveAsync(metadata, ct);

            await _audit.RecordAsync(new AuditRecord
            {
                Event = status == BackupStatus.Verified ? AuditEventType.BackupCompleted : AuditEventType.BackupFailed,
                BackupId = backupId,
                Source = sourceRoot,
                Destination = finalRelativePath,
                Result = status == BackupStatus.Verified ? "success" : "failure",
            }, ct);

            return new BackupResult { Metadata = metadata, SkippedFiles = skipped };
        }
        catch (Exception ex)
        {
            // A half-written temp artifact is garbage: remove it rather than leave it for `repair`.
            if (tmpCreated)
            {
                try { await _storage.DeleteAsync(tmpRelativePath); } catch { /* cleanup must not mask the original failure */ }
            }

            await SwallowAsync(_audit.RecordAsync(new AuditRecord
            {
                Event = AuditEventType.BackupFailed,
                BackupId = backupId,
                Source = source.Path,
                Result = "failure",
                Detail = ex.Message,
            }));

            if (ex is LogBackupException or OperationCanceledException) throw;
            throw new LogBackupException($"Backup failed: {ex.Message}", ex);
        }
    }

    private enum FileOutcome { Added, Unchanged, Unreadable }

    /// <summary>Adds one file to the archive, or reports why it was not added.</summary>
    private async Task<(BackupFileEntry? Entry, FileOutcome Outcome)> AddFileAsync(TarGzWriter tar, string file, string relative, IncrementalBaseline? baseline, CancellationToken ct)
    {
        FileInfo info;
        try
        {
            info = new FileInfo(file);
            if (!info.Exists) return (null, FileOutcome.Unreadable);
            if (baseline is not null && IsUnchanged(baseline, relative, info.Length, info.LastWriteTimeUtc.Ticks)) return (null, FileOutcome.Unchanged);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, FileOutcome.Unreadable);
        }

        var modifiedUtc = info.LastWriteTimeUtc;
        using var hash = _hashEngine.CreateAccumulator();

        if (info.Length <= InMemoryFileLimit)
        {
            var bytes = await SafeFileReader.TryReadAsync(file, ct);
            if (bytes is null) return (null, FileOutcome.Unreadable);

            hash.Append(bytes);
            await tar.AddAsync(relative, new MemoryStream(bytes, writable: false), modifiedUtc, ct);
            return (NewEntry(relative, bytes.Length, modifiedUtc, hash.Finish()), FileOutcome.Added);
        }

        await using var fs = await SafeFileReader.TryOpenAsync(file, ct);
        if (fs is null) return (null, FileOutcome.Unreadable);

        var length = fs.Length; // snapshot: a live log may keep growing while we read it
        await tar.AddAsync(relative, new BoundedReadStream(fs, length, hash), modifiedUtc, ct);
        return (NewEntry(relative, length, modifiedUtc, hash.Finish()), FileOutcome.Added);
    }

    private static BackupFileEntry NewEntry(string relative, long size, DateTimeOffset modifiedUtc, string hash) => new()
    {
        RelativePath = relative,
        OriginalSize = size,
        LastModifiedUtc = modifiedUtc,
        SourceHash = hash,
    };

    private static bool IsUnchanged(IncrementalBaseline baseline, string relative, long size, long mtimeTicks)
        => baseline.Files.TryGetValue(relative, out var fp) && fp.Size == size && fp.ModifiedUtcTicks == mtimeTicks;

    private static async Task SwallowAsync(Task task)
    {
        try { await task; } catch { /* cleanup must not mask the original failure */ }
    }

    private static string GenerateBackupId()
    {
        // 32 random bits (was Random.Shared 0..998): two backups started in the same second no longer collide.
        var suffix = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        return $"{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{suffix}";
    }

    private static string GetPlatformName()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return "windows";
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return "linux";
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) return "macos";
        return RuntimeInformation.OSDescription;
    }
}
