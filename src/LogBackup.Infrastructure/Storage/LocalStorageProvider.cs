using LogBackup.Core.Abstractions;
using LogBackup.Core.Exceptions;

namespace LogBackup.Infrastructure.Storage;

/// <summary>Local-disk implementation of IStorageProvider, rooted at a base directory.</summary>
public sealed class LocalStorageProvider : IStorageProvider
{
    private readonly string _rootDirectory;
    private readonly string _rootWithSeparator;

    public LocalStorageProvider(string rootDirectory)
    {
        _rootDirectory = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        _rootWithSeparator = _rootDirectory + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(_rootDirectory);
    }

    /// <summary>
    /// Resolves a store-relative path to an absolute one and refuses anything that leaves the root.
    /// Paths come from the metadata index, which is just a file on disk: a tampered row must not be
    /// able to make retention/delete/restore touch arbitrary files.
    /// </summary>
    public string GetAbsolutePath(string relativePath)
    {
        var full = Path.GetFullPath(Path.Combine(_rootDirectory, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (full != _rootDirectory && !full.StartsWith(_rootWithSeparator, StringComparison.Ordinal))
        {
            throw new LogBackupException($"Path escapes the backup storage root: {relativePath}");
        }
        return full;
    }

    public async Task WriteFileAsync(string relativePath, Stream content, CancellationToken ct = default)
    {
        await using var fs = await OpenWriteAsync(relativePath, ct);
        await content.CopyToAsync(fs, 81920, ct);
    }

    public Task<Stream> OpenWriteAsync(string relativePath, CancellationToken ct = default)
    {
        var fullPath = GetAbsolutePath(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        Stream stream = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        return Task.FromResult(stream);
    }

    public Task<Stream> OpenReadAsync(string relativePath, CancellationToken ct = default)
    {
        var fullPath = GetAbsolutePath(relativePath);
        Stream stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        return Task.FromResult(stream);
    }

    public Task<bool> ExistsAsync(string relativePath, CancellationToken ct = default)
        => Task.FromResult(File.Exists(GetAbsolutePath(relativePath)));

    public Task DeleteAsync(string relativePath, CancellationToken ct = default)
    {
        var fullPath = GetAbsolutePath(relativePath);
        if (File.Exists(fullPath))
        {
            File.Delete(fullPath);
        }
        return Task.CompletedTask;
    }

    public Task MoveAsync(string sourceRelativePath, string destinationRelativePath, CancellationToken ct = default)
    {
        var src = GetAbsolutePath(sourceRelativePath);
        var dst = GetAbsolutePath(destinationRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        File.Move(src, dst, overwrite: false); // never silently replace an existing backup
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> ListFilesAsync(string relativeDirectory, string searchPattern, CancellationToken ct = default)
    {
        var dir = GetAbsolutePath(relativeDirectory);
        if (!Directory.Exists(dir))
        {
            return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        }

        IReadOnlyList<string> files = Directory.EnumerateFiles(dir, searchPattern, SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(_rootDirectory, f).Replace(Path.DirectorySeparatorChar, '/'))
            .ToList();
        return Task.FromResult(files);
    }
}
