using System.Security.Cryptography;
using LogBackup.Core.Backup;
using LogBackup.Core.Exceptions;
using LogBackup.Core.Models;
using LogBackup.Infrastructure.Database;
using LogBackup.Infrastructure.KeyStore;
using LogBackup.Infrastructure.Storage;

namespace LogBackup.Tests;

public class HardeningTests
{
    [Fact]
    public async Task IncrementalChainOnlyBacksUpWhatActuallyChanged()
    {
        using var h = new TestHarness();
        for (var i = 0; i < 20; i++) h.WriteSourceFile($"f{i}.log", "seed" + i);
        var source = new BackupSourceConfig { Path = h.SourceDir, Recursive = true };
        await h.BackupEngine.CreateBackupAsync(source, h.KeyId, BackupMode.Full);

        // Regression: an incremental used to be diffed only against the PREVIOUS run, so every file
        // untouched in the last run was re-backed-up and counts alternated 1, 19, 2, 18, ...
        for (var round = 1; round <= 4; round++)
        {
            await Task.Delay(1100);
            h.WriteSourceFile($"f{round}.log", $"changed in round {round}");
            var inc = await h.BackupEngine.CreateBackupAsync(source, h.KeyId, BackupMode.Incremental);
            Assert.Equal(1, inc.Metadata.FileCount);
        }

        await Task.Delay(1100);
        var none = await h.BackupEngine.CreateBackupAsync(source, h.KeyId, BackupMode.Incremental);
        Assert.Equal(0, none.Metadata.FileCount);
    }

    [Fact]
    public async Task ConcurrentBackupsGetDistinctIdsAndAllSurvive()
    {
        using var h = new TestHarness();
        h.WriteSourceFile("a.log", "x");
        var source = new BackupSourceConfig { Path = h.SourceDir, Recursive = true };

        var results = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ =>
            h.BackupEngine.CreateBackupAsync(source, h.KeyId, BackupMode.Full)));

        Assert.Equal(24, results.Select(r => r.Metadata.BackupId).Distinct().Count());
        Assert.Equal(24, (await h.MetadataStore.ListAsync()).Count);
        foreach (var r in results) Assert.True(await h.Storage.ExistsAsync(r.Metadata.ArtifactFileName));
    }

    [Fact]
    public async Task LargeFileIsStreamedAndRestoredByteForByte()
    {
        using var h = new TestHarness();
        var big = RandomNumberGenerator.GetBytes((int)BackupEngine.InMemoryFileLimit + 123_457); // > in-memory threshold
        File.WriteAllBytes(Path.Combine(h.SourceDir, "big.log"), big);
        h.WriteSourceFile("small.log", "s");

        var source = new BackupSourceConfig { Path = h.SourceDir, Recursive = true };
        var backup = await h.BackupEngine.CreateBackupAsync(source, h.KeyId, BackupMode.Full);
        Assert.Equal(BackupStatus.Verified, backup.Metadata.Status);

        var restored = await h.RestoreEngine.RestoreAsync(new LogBackup.Core.Restoration.RestoreOptions { BackupId = backup.Metadata.BackupId });
        Assert.Equal(big, File.ReadAllBytes(Path.Combine(restored.RestoreDirectory, "big.log")));

        var stored = backup.Metadata.Files.Single(f => f.RelativePath == "big.log");
        using var sha = SHA256.Create();
        Assert.Equal(Convert.ToHexString(sha.ComputeHash(big)).ToLowerInvariant(), stored.SourceHash);
    }

    [Fact]
    public async Task SymlinkedFilesInSourceAreNotFollowed()
    {
        using var h = new TestHarness();
        h.WriteSourceFile("real.log", "real");
        var secret = Path.Combine(h.RootDir, "secret.log");
        File.WriteAllText(secret, "top secret");
        try { File.CreateSymbolicLink(Path.Combine(h.SourceDir, "link.log"), secret); }
        catch (Exception) { return; } // needs privileges on Windows

        var source = new BackupSourceConfig { Path = h.SourceDir, Recursive = true };
        var backup = await h.BackupEngine.CreateBackupAsync(source, h.KeyId, BackupMode.Full);
        Assert.Equal(new[] { "real.log" }, backup.Metadata.Files.Select(f => f.RelativePath));
    }

    [Fact]
    public async Task TamperedIndexCannotPointStorageOutsideItsRoot()
    {
        using var h = new TestHarness();
        var victim = Path.Combine(h.RootDir, "victim.txt");
        File.WriteAllText(victim, "important");

        await h.MetadataStore.SaveAsync(new BackupMetadata
        {
            BackupId = "evil",
            Source = h.SourceDir,
            CreatedAtUtc = DateTimeOffset.UtcNow.AddDays(-400),
            Status = BackupStatus.Verified,
            ArtifactFileName = "../../victim.txt",
        });

        await Assert.ThrowsAsync<LogBackupException>(() =>
            h.RetentionEngine.ApplyAsync(new RetentionConfig { KeepDays = 1 }));
        Assert.True(File.Exists(victim));
        Assert.Throws<LogBackupException>(() => h.Storage.GetAbsolutePath("../outside"));
        Assert.Throws<LogBackupException>(() => h.Storage.GetAbsolutePath(Path.GetFullPath(victim)));
    }

    [Fact]
    public async Task MalformedEnvKeyIsAnErrorNotASilentFallbackToAnotherKey()
    {
        var dir = Path.Combine(Path.GetTempPath(), "keys-" + Guid.NewGuid().ToString("N"));
        try
        {
            Environment.SetEnvironmentVariable("LOGBACKUP_KEY_BROKEN_KEY", "not-base64!!");
            var provider = new CompositeKeyProvider(new EnvironmentKeyProvider(), new FileKeyProvider(dir));

            var ex = await Assert.ThrowsAsync<KeyAccessException>(() => provider.GetOrCreateKeyAsync("broken-key"));
            Assert.IsNotType<KeyNotConfiguredException>(ex);
            Assert.Empty(Directory.GetFiles(dir)); // nothing was minted behind the user's back
        }
        finally
        {
            Environment.SetEnvironmentVariable("LOGBACKUP_KEY_BROKEN_KEY", null);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task BackupWithBadKeyFailsCleanlyAndLeavesNoTempArtifact()
    {
        using var h = new TestHarness();
        h.WriteSourceFile("a.log", "x");
        var source = new BackupSourceConfig { Path = h.SourceDir, Recursive = true };

        // Regression: the open temp file used to block cleanup and the IOException masked the real key error.
        await Assert.ThrowsAnyAsync<KeyAccessException>(() => h.BackupEngine.CreateBackupAsync(source, "no-such-key-configured", BackupMode.Full));
        Assert.Empty(Directory.GetFiles(Path.Combine(h.RootDir, "backup"), "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task RestoreNeverCreatesAMissingKey()
    {
        var dir = Path.Combine(Path.GetTempPath(), "keys-" + Guid.NewGuid().ToString("N"));
        try
        {
            var provider = new FileKeyProvider(dir);
            await Assert.ThrowsAsync<KeyNotConfiguredException>(() => provider.GetExistingKeyAsync("absent"));
            Assert.Empty(Directory.GetFiles(dir));

            var created = await provider.GetOrCreateKeyAsync("present");
            Assert.Equal(created, await provider.GetExistingKeyAsync("present"));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task ConcurrentKeyCreationYieldsASingleKey()
    {
        var dir = Path.Combine(Path.GetTempPath(), "keys-" + Guid.NewGuid().ToString("N"));
        try
        {
            var provider = new FileKeyProvider(dir);
            var keys = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => provider.GetOrCreateKeyAsync("race"))));
            Assert.Single(keys.Select(Convert.ToBase64String).Distinct());
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task LegacyV1DatabaseIsMigratedInPlace()
    {
        var db = Path.Combine(Path.GetTempPath(), "legacy-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            var file = new BackupFileEntry { RelativePath = "a.log", OriginalSize = 5, LastModifiedUtc = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), SourceHash = "h" };
            var legacy = new BackupMetadata { BackupId = "old-1", Source = "/src", CreatedAtUtc = DateTimeOffset.UtcNow, Status = BackupStatus.Verified, BackupMode = "full", Files = { file } };

            using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "CREATE TABLE backups (backup_id TEXT PRIMARY KEY, created_at_utc TEXT NOT NULL, status TEXT NOT NULL, locked INTEGER NOT NULL DEFAULT 0, json TEXT NOT NULL);" +
                                  "INSERT INTO backups VALUES ('old-1', '2026-01-01T00:00:00.0000000+00:00', 'Verified', 0, $j);";
                cmd.Parameters.AddWithValue("$j", System.Text.Json.JsonSerializer.Serialize(legacy));
                cmd.ExecuteNonQuery();
            }

            var store = new SqliteMetadataStore(db);
            var got = await store.GetAsync("old-1");
            Assert.Equal("a.log", Assert.Single(got!.Files).RelativePath);
            var baseline = await store.GetIncrementalBaselineAsync("/src");
            Assert.Equal("old-1", baseline.LatestBackupId);
            Assert.True(baseline.Files.ContainsKey("a.log"));
            Assert.Empty((await store.ListAsync()).Single().Files); // list stays lightweight
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(db) + "*")) try { File.Delete(f); } catch { }
        }
    }

    [Fact]
    public async Task RetentionAlsoRemovesSidecarFiles()
    {
        using var h = new TestHarness();
        h.WriteSourceFile("a.log", "x");
        var source = new BackupSourceConfig { Path = h.SourceDir, Recursive = true };
        await h.BackupEngine.CreateBackupAsync(source, h.KeyId, BackupMode.Full);
        await Task.Delay(1100);
        await h.BackupEngine.CreateBackupAsync(source, h.KeyId, BackupMode.Full);

        await h.RetentionEngine.ApplyAsync(new RetentionConfig { KeepCount = 1 });

        var remaining = Directory.GetFiles(Path.Combine(h.RootDir, "backup"), "backup_*", SearchOption.AllDirectories);
        Assert.Equal(3, remaining.Length); // one backup = .enc + .metadata.json + .sha256
    }
}
