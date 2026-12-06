using LogBackup.Core.Exceptions;
using LogBackup.Core.IO;

namespace LogBackup.Tests;

public class TarGzTests
{
    internal static async Task<MemoryStream> PackAsync(params (string Name, byte[] Data)[] entries)
    {
        var ms = new MemoryStream();
        var writer = new TarGzWriter(ms);
        foreach (var (name, data) in entries)
        {
            await writer.AddAsync(name, new MemoryStream(data), DateTimeOffset.UtcNow);
        }
        await writer.DisposeAsync();
        ms.Position = 0;
        return ms;
    }

    private static string TempDir() => Path.Combine(Path.GetTempPath(), "targz-test-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task PackThenExtractRoundTripsFileContentAndRelativePaths()
    {
        using var gz = await PackAsync(("app.log", "hello"u8.ToArray()), ("nested/error.log", "boom"u8.ToArray()));
        var destDir = TempDir();
        try
        {
            var filesWritten = await TarGzExtractor.ExtractAsync(gz, destDir, overwrite: false);

            Assert.Equal(2, filesWritten);
            Assert.Equal("hello", File.ReadAllText(Path.Combine(destDir, "app.log")));
            Assert.Equal("boom", File.ReadAllText(Path.Combine(destDir, "nested", "error.log")));
        }
        finally { if (Directory.Exists(destDir)) Directory.Delete(destDir, true); }
    }

    [Theory]
    [InlineData("../escape.log")]
    [InlineData("a/../../escape.log")]
    [InlineData("/etc/escape.log")]
    [InlineData("\\escape.log")]
    public async Task ExtractRejectsPathTraversalEntries(string name)
    {
        using var gz = await PackAsync((name, "pwned"u8.ToArray()));
        var destDir = TempDir();
        try
        {
            await Assert.ThrowsAsync<LogBackupException>(() => TarGzExtractor.ExtractAsync(gz, destDir, overwrite: false));
            Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(destDir)!, "escape.log")));
        }
        finally { if (Directory.Exists(destDir)) Directory.Delete(destDir, true); }
    }

    [Fact]
    public async Task ExtractEnforcesTotalSizeCapAgainstDecompressionBombs()
    {
        using var gz = await PackAsync(("big.log", new byte[2 * 1024 * 1024])); // compresses to a few KB
        var destDir = TempDir();
        try
        {
            await Assert.ThrowsAsync<LogBackupException>(() =>
                TarGzExtractor.ExtractAsync(gz, destDir, overwrite: false, maxTotalBytes: 1024 * 1024));
            Assert.False(File.Exists(Path.Combine(destDir, "big.log")));
        }
        finally { if (Directory.Exists(destDir)) Directory.Delete(destDir, true); }
    }

    [Fact]
    public async Task FailedExtractionRollsBackFilesAlreadyWritten()
    {
        using var gz = await PackAsync(("ok.log", "fine"u8.ToArray()), ("../bad.log", "x"u8.ToArray()));
        var destDir = TempDir();
        try
        {
            await Assert.ThrowsAsync<LogBackupException>(() => TarGzExtractor.ExtractAsync(gz, destDir, overwrite: false));
            Assert.False(File.Exists(Path.Combine(destDir, "ok.log")));
        }
        finally { if (Directory.Exists(destDir)) Directory.Delete(destDir, true); }
    }

    [Fact]
    public async Task ExtractRefusesToFollowSymlinkedDirectory()
    {
        var destDir = TempDir();
        var outside = TempDir();
        Directory.CreateDirectory(destDir);
        Directory.CreateDirectory(outside);
        try
        {
            try { Directory.CreateSymbolicLink(Path.Combine(destDir, "link"), outside); }
            catch (Exception) { return; } // symlink creation needs privileges on Windows; nothing to assert then

            using var gz = await PackAsync(("link/evil.log", "pwned"u8.ToArray()));
            await Assert.ThrowsAsync<LogBackupException>(() => TarGzExtractor.ExtractAsync(gz, destDir, overwrite: true));
            Assert.Empty(Directory.GetFiles(outside));
        }
        finally
        {
            if (Directory.Exists(destDir)) Directory.Delete(destDir, true);
            if (Directory.Exists(outside)) Directory.Delete(outside, true);
        }
    }
}
