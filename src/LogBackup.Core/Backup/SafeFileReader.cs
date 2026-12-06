namespace LogBackup.Core.Backup;

/// <summary>
/// Reads a file for backup without ever writing to it, retrying briefly against transient
/// locks (e.g. another process still writing the log). Returns null - rather than throwing -
/// when the file could not be read after retries, so the caller can skip it and keep going.
/// </summary>
public static class SafeFileReader
{
    private const int MaxRetries = 3;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>Reads the whole file (use only for files known to be small).</summary>
    public static async Task<byte[]?> TryReadAsync(string path, CancellationToken ct = default)
    {
        await using var fs = await TryOpenAsync(path, ct);
        if (fs is null) return null;
        try
        {
            using var ms = new MemoryStream(capacity: (int)Math.Min(fs.Length, int.MaxValue / 2));
            await fs.CopyToAsync(ms, ct);
            return ms.ToArray();
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>Opens the file for shared reading with the same retry/skip semantics; null if it cannot be opened.</summary>
    public static async Task<FileStream?> TryOpenAsync(string path, CancellationToken ct = default)
    {
        for (var attempt = 1; attempt <= MaxRetries; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 81920, useAsync: true);
            }
            catch (IOException) when (attempt < MaxRetries)
            {
                await Task.Delay(RetryDelay, ct);
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
            catch (IOException)
            {
                return null;
            }
        }
        return null;
    }
}
