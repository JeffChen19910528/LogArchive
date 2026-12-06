using System.Formats.Tar;
using System.IO.Compression;
using LogBackup.Core.Exceptions;

namespace LogBackup.Core.IO;

/// <summary>
/// Streaming extraction of a gzip-compressed tar to a destination directory. Defensive by design,
/// since the archive is untrusted input from the extractor's point of view:
/// <list type="bullet">
/// <item>entry paths that resolve outside the destination are rejected (zip-slip) - rooted paths,
/// <c>..</c>, and (on Windows) alternate-data-stream / invalid-character names included;</item>
/// <item>only regular files are written - symlinks, hardlinks and device nodes are refused;</item>
/// <item>existing symlinks/junctions inside the destination are never followed;</item>
/// <item>total extracted size and entry count are capped (decompression-bomb guard);</item>
/// <item>without <c>overwrite</c> files are created with CreateNew, so there is no check-then-write race;</item>
/// <item>if extraction fails midway, files created by this run are removed so no partial restore is left behind.</item>
/// </list>
/// </summary>
public static class TarGzExtractor
{
    public const long DefaultMaxTotalBytes = long.MaxValue;
    public const int DefaultMaxEntries = 10_000_000;

    /// <returns>The number of files written.</returns>
    public static async Task<int> ExtractAsync(
        Stream gzipCompressedTar,
        string destinationRoot,
        bool overwrite,
        CancellationToken ct = default,
        long maxTotalBytes = DefaultMaxTotalBytes,
        int maxEntries = DefaultMaxEntries)
    {
        var fullRoot = Path.GetFullPath(destinationRoot);
        Directory.CreateDirectory(fullRoot);

        var created = new List<string>();
        var verifiedDirs = new HashSet<string>(StringComparer.Ordinal) { fullRoot };
        long totalBytes = 0;
        var entries = 0;

        try
        {
            await using var gzip = new GZipStream(gzipCompressedTar, CompressionMode.Decompress, leaveOpen: true);
            using var tarReader = new TarReader(gzip, leaveOpen: true);

            while (await tarReader.GetNextEntryAsync(copyData: false, cancellationToken: ct) is { } entry)
            {
                if (entry.EntryType is TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes)
                {
                    continue;
                }
                if (entry.EntryType == TarEntryType.Directory)
                {
                    EnsureDirectorySafe(fullRoot, ResolveSafeDestination(fullRoot, entry.Name), verifiedDirs);
                    continue;
                }
                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                {
                    throw new LogBackupException($"Refusing to restore unsupported archive entry '{entry.Name}' of type {entry.EntryType}.");
                }

                if (++entries > maxEntries)
                {
                    throw new LogBackupException($"Archive has more than {maxEntries} entries; refusing to extract (possible decompression bomb).");
                }
                totalBytes += entry.Length;
                if (totalBytes > maxTotalBytes)
                {
                    throw new LogBackupException($"Archive expands beyond the expected {maxTotalBytes} bytes; refusing to extract (possible decompression bomb).");
                }

                var destPath = ResolveSafeDestination(fullRoot, entry.Name);
                EnsureDirectorySafe(fullRoot, Path.GetDirectoryName(destPath)!, verifiedDirs);

                if (File.Exists(destPath) || Directory.Exists(destPath))
                {
                    if (!overwrite)
                    {
                        throw new LogBackupException(
                            $"Restore target already exists: {destPath}. Pass --overwrite to allow overwriting existing files.");
                    }
                    if (new FileInfo(destPath).Attributes.HasFlag(FileAttributes.ReparsePoint) || Directory.Exists(destPath))
                    {
                        throw new LogBackupException($"Refusing to overwrite link or directory at {destPath}.");
                    }
                }

                var existed = File.Exists(destPath);
                await using (var outFile = new FileStream(destPath, overwrite ? FileMode.Create : FileMode.CreateNew,
                    FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    if (!existed) created.Add(destPath);
                    if (entry.DataStream is not null)
                    {
                        await entry.DataStream.CopyToAsync(outFile, 81920, ct);
                    }
                }
            }
        }
        catch
        {
            Rollback(created);
            throw;
        }

        return entries;
    }

    private static void Rollback(List<string> created)
    {
        foreach (var f in created)
        {
            try { File.Delete(f); } catch { /* best effort */ }
        }
    }

    /// <summary>Prevents path traversal / zip-slip style attacks from malicious archive entry names.</summary>
    private static string ResolveSafeDestination(string fullRoot, string entryName)
    {
        if (string.IsNullOrWhiteSpace(entryName) || Path.IsPathRooted(entryName) || entryName.StartsWith('/') || entryName.StartsWith('\\'))
        {
            throw new LogBackupException($"Refusing to restore entry with unsafe path: {entryName}");
        }
        if (OperatingSystem.IsWindows() && (entryName.Contains(':') || entryName.IndexOfAny(Path.GetInvalidFileNameChars().Where(c => c is not ('/' or '\\')).ToArray()) >= 0))
        {
            throw new LogBackupException($"Refusing to restore entry with unsafe path: {entryName}");
        }

        var rootWithSeparator = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        var combined = Path.GetFullPath(Path.Combine(fullRoot, entryName));

        if (!combined.StartsWith(rootWithSeparator, StringComparison.Ordinal) && combined != fullRoot)
        {
            throw new LogBackupException($"Refusing to restore entry with unsafe path: {entryName}");
        }

        return combined;
    }

    /// <summary>Creates <paramref name="dir"/> below the root, refusing to traverse any existing symlink/junction on the way.</summary>
    private static void EnsureDirectorySafe(string fullRoot, string dir, HashSet<string> verified)
    {
        if (verified.Contains(dir)) return;

        var parent = Path.GetDirectoryName(dir);
        if (parent is not null && parent.Length >= fullRoot.Length) EnsureDirectorySafe(fullRoot, parent, verified);

        if (Directory.Exists(dir))
        {
            if (new DirectoryInfo(dir).Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new LogBackupException($"Refusing to restore through a symbolic link / junction: {dir}");
            }
        }
        else
        {
            Directory.CreateDirectory(dir);
        }
        verified.Add(dir);
    }
}
