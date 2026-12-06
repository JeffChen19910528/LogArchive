// Stress / benchmark harness. Each scenario runs in its own process so peak memory is per-scenario:
//   dotnet run -c Release --project tests/LogBackup.Stress -- <scenario> [size]
// Scenarios: big [MB] | many [files] | chain [files] | meta [backups] | concurrent [n] | retention [backups]
using System.Diagnostics;
using System.Security.Cryptography;
using LogBackup.Core.Backup;
using LogBackup.Core.Encryption;
using LogBackup.Core.Hashing;
using LogBackup.Core.Models;
using LogBackup.Core.Restoration;
using LogBackup.Core.Retention;
using LogBackup.Infrastructure.Audit;
using LogBackup.Infrastructure.Database;
using LogBackup.Infrastructure.KeyStore;
using LogBackup.Infrastructure.Storage;

var scenario = args.Length > 0 ? args[0] : "help";
var size = args.Length > 1 ? int.Parse(args[1]) : 0;

Environment.SetEnvironmentVariable("LOGBACKUP_KEY_STRESS", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
var root = Path.Combine(Path.GetTempPath(), "logbackup-stress-" + Guid.NewGuid().ToString("N"));
var src = Path.Combine(root, "logs");
Directory.CreateDirectory(src);

var storage = new LocalStorageProvider(Path.Combine(root, "backup"));
var store = new SqliteMetadataStore(Path.Combine(root, "backup", "index", "backup.db"));
var audit = new FileAuditLogger(Path.Combine(root, "audit"));
var enc = new AesGcmEncryptionEngine(new EnvironmentKeyProvider());
var hash = new HashEngine("SHA-256");
var backup = new BackupEngine(enc, hash, storage, store, audit);
var restore = new RestoreEngine(enc, hash, storage, store, audit, Path.Combine(root, "restore"));
var retention = new RetentionEngine(store, storage, audit);
var source = new BackupSourceConfig { Path = src, Recursive = true, Include = new() { "*.log" } };

try
{
    switch (scenario)
    {
        case "big": await Big(size == 0 ? 256 : size); break;
        case "many": await Many(size == 0 ? 20000 : size); break;
        case "chain": await Chain(size == 0 ? 2000 : size); break;
        case "meta": await Meta(size == 0 ? 200 : size); break;
        case "concurrent": await Concurrent(size == 0 ? 40 : size); break;
        case "retention": await Retention(size == 0 ? 1000 : size); break;
        default: Console.WriteLine("scenarios: big many chain meta concurrent retention"); break;
    }
}
finally
{
    var p = Process.GetCurrentProcess();
    Console.WriteLine($"[{scenario}] PEAK working set: {p.PeakWorkingSet64 / 1024 / 1024} MB");
    try { Directory.Delete(root, true); } catch { }
}

static string Ms(Stopwatch sw) => $"{sw.Elapsed.TotalSeconds:F2}s";

async Task Big(int mb)
{
    var path = Path.Combine(src, "huge.log");
    await using (var fs = File.Create(path))
    {
        var line = System.Text.Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("2026-01-01 INFO request handled id=12345 user=abc latency=12ms\n", 1000)));
        for (long written = 0; written < (long)mb * 1024 * 1024; written += line.Length) await fs.WriteAsync(line);
    }
    var sw = Stopwatch.StartNew();
    var r = await backup.CreateBackupAsync(source, "stress", BackupMode.Full);
    Console.WriteLine($"backup {mb}MB: {Ms(sw)} status={r.Metadata.Status} -> {r.Metadata.EncryptedSize / 1024 / 1024}MB  ({mb / sw.Elapsed.TotalSeconds:F1} MB/s)");
    sw.Restart();
    var rr = await restore.RestoreAsync(new RestoreOptions { BackupId = r.Metadata.BackupId });
    Console.WriteLine($"restore: {Ms(sw)} files={rr.FilesRestored}");
}

async Task Many(int files)
{
    var rnd = new Random(1);
    for (var i = 0; i < files; i++)
    {
        var dir = Path.Combine(src, $"d{i % 50}");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, $"f{i}.log"), new string('x', 2048) + i);
    }
    var sw = Stopwatch.StartNew();
    var r = await backup.CreateBackupAsync(source, "stress", BackupMode.Full);
    Console.WriteLine($"full backup {files} files: {Ms(sw)} count={r.Metadata.FileCount}");
    await Task.Delay(30);
    for (var i = 0; i < files; i += 100) await File.AppendAllTextAsync(Path.Combine(src, $"d{i % 50}", $"f{i}.log"), "more");
    sw.Restart();
    var inc = await backup.CreateBackupAsync(source, "stress", BackupMode.Incremental);
    Console.WriteLine($"incremental ({files / 100} changed): {Ms(sw)} count={inc.Metadata.FileCount}");
    sw.Restart();
    var rr = await restore.RestoreAsync(new RestoreOptions { BackupId = r.Metadata.BackupId });
    Console.WriteLine($"restore full: {Ms(sw)} files={rr.FilesRestored}");
}

// Correctness + cost of incremental chains: each round touches 10 files, so each incremental
// should contain ~10 files regardless of chain length.
async Task Chain(int files)
{
    for (var i = 0; i < files; i++) await File.WriteAllTextAsync(Path.Combine(src, $"f{i}.log"), "seed" + i);
    await backup.CreateBackupAsync(source, "stress", BackupMode.Full);
    var counts = new List<int>();
    var sw = Stopwatch.StartNew();
    for (var round = 0; round < 12; round++)
    {
        await Task.Delay(1100); // distinct backup ids / mtimes
        for (var i = 0; i < 10; i++) await File.AppendAllTextAsync(Path.Combine(src, $"f{round * 10 + i}.log"), "x");
        var r = await backup.CreateBackupAsync(source, "stress", BackupMode.Incremental);
        counts.Add(r.Metadata.FileCount);
    }
    Console.WriteLine($"incremental file counts per round (expect 10 each): {string.Join(",", counts)}  total={Ms(sw)}");
}

async Task Meta(int backups)
{
    var files = Enumerable.Range(0, 2000).Select(i => new BackupFileEntry { RelativePath = $"d/f{i}.log", OriginalSize = 2048, LastModifiedUtc = DateTimeOffset.UtcNow, SourceHash = new string('a', 64) }).ToList();
    var sw = Stopwatch.StartNew();
    for (var i = 0; i < backups; i++)
        await store.SaveAsync(new BackupMetadata { BackupId = $"b{i:D5}", Source = src, CreatedAtUtc = DateTimeOffset.UtcNow.AddMinutes(i), Status = BackupStatus.Verified, Files = files }, default);
    Console.WriteLine($"save {backups} backups x 2000 files: {Ms(sw)}");
    sw.Restart();
    var all = await store.ListAsync();
    Console.WriteLine($"ListAsync: {Ms(sw)} ({all.Count})");
    sw.Restart();
    await File.WriteAllTextAsync(Path.Combine(src, "a.log"), "x");
    await backup.CreateBackupAsync(source, "stress", BackupMode.Incremental);
    Console.WriteLine($"incremental backup against {backups}-backup history: {Ms(sw)}");
}

async Task Concurrent(int n)
{
    await File.WriteAllTextAsync(Path.Combine(src, "a.log"), "x");
    var sw = Stopwatch.StartNew();
    var results = await Task.WhenAll(Enumerable.Range(0, n).Select(async _ =>
    {
        try { return (await backup.CreateBackupAsync(source, "stress", BackupMode.Full)).Metadata.BackupId; }
        catch (Exception ex) { return "ERR:" + ex.GetType().Name + ":" + ex.Message[..Math.Min(60, ex.Message.Length)]; }
    }));
    var ok = results.Where(r => !r.StartsWith("ERR")).ToList();
    Console.WriteLine($"{n} concurrent backups in {Ms(sw)}: ok={ok.Count} unique-ids={ok.Distinct().Count()} errors={results.Count(r => r.StartsWith("ERR"))}");
    foreach (var e in results.Where(r => r.StartsWith("ERR")).Distinct().Take(3)) Console.WriteLine("  " + e);
    Console.WriteLine($"indexed backups: {(await store.ListAsync()).Count}");
}

async Task Retention(int n)
{
    for (var i = 0; i < n; i++)
    {
        var rel = $"2026/01/01/b{i}.enc";
        await storage.WriteFileAsync(rel, new MemoryStream(new byte[16]));
        await store.SaveAsync(new BackupMetadata { BackupId = $"b{i:D5}", Source = src, CreatedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-i), Status = BackupStatus.Verified, ArtifactFileName = rel }, default);
    }
    var sw = Stopwatch.StartNew();
    var rep = await retention.ApplyAsync(new RetentionConfig { KeepCount = 10 });
    Console.WriteLine($"retention over {n} backups: {Ms(sw)} deleted={rep.Deleted.Count}");
}
