using System.Formats.Tar;
using System.IO.Compression;

namespace LogBackup.Core.IO;

/// <summary>
/// Streaming tar+gzip writer: entries go straight to the output stream, so memory use is
/// independent of archive size. The single place that knows the on-disk archive format.
/// </summary>
public sealed class TarGzWriter : IAsyncDisposable
{
    private readonly GZipStream _gzip;
    private readonly TarWriter _tar;
    private bool _disposed;

    /// <param name="output">Receives the gzip bytes; left open on dispose.</param>
    public TarGzWriter(Stream output, CompressionLevel level = CompressionLevel.Optimal)
    {
        _gzip = new GZipStream(output, level, leaveOpen: true);
        _tar = new TarWriter(_gzip, TarEntryFormat.Pax, leaveOpen: true);
    }

    /// <param name="data">A seekable stream yielding exactly its <c>Length</c> bytes (see <see cref="BoundedReadStream"/>).</param>
    public async Task AddAsync(string relativePath, Stream data, DateTimeOffset modifiedUtc, CancellationToken ct = default)
    {
        var entry = new PaxTarEntry(TarEntryType.RegularFile, relativePath.Replace('\\', '/'))
        {
            DataStream = data,
            ModificationTime = modifiedUtc,
        };
        await _tar.WriteEntryAsync(entry, ct);
    }

    /// <summary>Writes the tar trailer and gzip footer. Must run before the underlying stream is finalized.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _tar.DisposeAsync();
        await _gzip.DisposeAsync();
    }

}
