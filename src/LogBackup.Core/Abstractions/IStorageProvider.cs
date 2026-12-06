namespace LogBackup.Core.Abstractions;

/// <summary>
/// Abstracts the backing store for backup artifacts and metadata so local disk,
/// network shares, and object storage are interchangeable. Every path is relative to the
/// store's root; implementations must reject any path that escapes it.
/// </summary>
public interface IStorageProvider
{
    Task WriteFileAsync(string relativePath, Stream content, CancellationToken ct = default);

    /// <summary>Opens a write-only stream for incremental writing (the caller disposes it).</summary>
    Task<Stream> OpenWriteAsync(string relativePath, CancellationToken ct = default);

    Task<Stream> OpenReadAsync(string relativePath, CancellationToken ct = default);
    Task<bool> ExistsAsync(string relativePath, CancellationToken ct = default);
    Task DeleteAsync(string relativePath, CancellationToken ct = default);

    /// <summary>Atomically moves a file; refuses to replace an existing destination.</summary>
    Task MoveAsync(string sourceRelativePath, string destinationRelativePath, CancellationToken ct = default);

    Task<IReadOnlyList<string>> ListFilesAsync(string relativeDirectory, string searchPattern, CancellationToken ct = default);
    string GetAbsolutePath(string relativePath);
}
