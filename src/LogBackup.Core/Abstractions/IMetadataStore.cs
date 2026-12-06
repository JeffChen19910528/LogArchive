using LogBackup.Core.Models;

namespace LogBackup.Core.Abstractions;

/// <summary>Index of all known backups, used by list/verify/restore/retention. Backed by SQLite.</summary>
public interface IMetadataStore
{
    Task SaveAsync(BackupMetadata metadata, CancellationToken ct = default);

    /// <summary>Returns one backup including its per-file entries.</summary>
    Task<BackupMetadata?> GetAsync(string backupId, CancellationToken ct = default);

    /// <summary>Lists all backups, newest first. Summaries only: <see cref="BackupMetadata.Files"/> is left empty (it can be huge).</summary>
    Task<IReadOnlyList<BackupMetadata>> ListAsync(CancellationToken ct = default);

    Task<IncrementalBaseline> GetIncrementalBaselineAsync(string source, CancellationToken ct = default);

    Task DeleteAsync(string backupId, CancellationToken ct = default);
    Task SetLockedAsync(string backupId, bool locked, CancellationToken ct = default);
    Task<bool> IsLockedAsync(string backupId, CancellationToken ct = default);

    /// <summary>All locked backup ids in one query (retention used to ask once per backup).</summary>
    Task<IReadOnlySet<string>> GetLockedIdsAsync(CancellationToken ct = default);
}
