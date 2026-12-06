using System.Text.Json;
using System.Text.Json.Nodes;
using LogBackup.Core.Abstractions;
using LogBackup.Core.Models;
using Microsoft.Data.Sqlite;

namespace LogBackup.Infrastructure.Database;

/// <summary>
/// SQLite-backed index of backup metadata (backup.db), used by list/verify/restore/retention/incremental.
///
/// Schema v2 keeps the per-file entries OUT of the per-backup JSON blob:
///   backups(backup_id, created_at_utc, status, locked, source, mode, json)   -- small summary row
///   backup_files(backup_id, rel_path, size, mtime_ticks, hash)                -- one row per file
/// so listing backups no longer parses (and holds in memory) every file of every backup, and the
/// incremental baseline is one indexed query instead of a scan of all history. Databases created by
/// earlier versions (schema v1, files inside the JSON) are migrated in place on first open.
/// </summary>
public sealed class SqliteMetadataStore : IMetadataStore
{
    private const int SchemaVersion = 2;
    private readonly string _connectionString;

    public SqliteMetadataStore(string databasePath)
    {
        var full = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = full, Pooling = true }.ToString();
        Initialize();
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);
        return conn;
    }

    private void Initialize()
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        // WAL: readers (list/verify) no longer block the writer and vice versa, which matters when
        // several backups/commands run concurrently. The mode is persistent in the db file.
        Exec(conn, "PRAGMA journal_mode=WAL;");

        var version = Convert.ToInt32(Scalar(conn, "PRAGMA user_version;"));
        if (version >= SchemaVersion) return;

        using var tx = conn.BeginTransaction();

        Exec(conn, """
            CREATE TABLE IF NOT EXISTS backups (
                backup_id TEXT PRIMARY KEY,
                created_at_utc TEXT NOT NULL,
                status TEXT NOT NULL,
                locked INTEGER NOT NULL DEFAULT 0,
                json TEXT NOT NULL
            );
            """);

        var columns = new HashSet<string>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM pragma_table_info('backups');";
            using var r = cmd.ExecuteReader();
            while (r.Read()) columns.Add(r.GetString(0));
        }
        if (!columns.Contains("source")) Exec(conn, "ALTER TABLE backups ADD COLUMN source TEXT NOT NULL DEFAULT '';");
        if (!columns.Contains("mode")) Exec(conn, "ALTER TABLE backups ADD COLUMN mode TEXT NOT NULL DEFAULT 'full';");

        Exec(conn, """
            CREATE TABLE IF NOT EXISTS backup_files (
                backup_id TEXT NOT NULL,
                rel_path TEXT NOT NULL,
                size INTEGER NOT NULL,
                mtime_ticks INTEGER NOT NULL,
                hash TEXT NOT NULL,
                PRIMARY KEY (backup_id, rel_path)
            ) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS idx_backups_source ON backups(source, status, created_at_utc);
            """);

        MigrateV1Rows(conn, tx);

        Exec(conn, $"PRAGMA user_version={SchemaVersion};");
        tx.Commit();
    }

    /// <summary>Moves per-file entries out of legacy JSON blobs and backfills the new summary columns.</summary>
    private static void MigrateV1Rows(SqliteConnection conn, SqliteTransaction tx)
    {
        var rows = new List<(string Id, string Json)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT backup_id, json FROM backups;";
            using var r = cmd.ExecuteReader();
            while (r.Read()) rows.Add((r.GetString(0), r.GetString(1)));
        }

        foreach (var (id, json) in rows)
        {
            var meta = JsonSerializer.Deserialize<BackupMetadata>(json);
            if (meta is null) continue;

            InsertFiles(conn, tx, id, meta.Files);

            using var upd = conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = "UPDATE backups SET source=$s, mode=$m, json=$j WHERE backup_id=$id;";
            upd.Parameters.AddWithValue("$s", meta.Source);
            upd.Parameters.AddWithValue("$m", meta.BackupMode);
            upd.Parameters.AddWithValue("$j", SerializeSummary(meta));
            upd.Parameters.AddWithValue("$id", id);
            upd.ExecuteNonQuery();
        }
    }

    private static string SerializeSummary(BackupMetadata metadata)
    {
        var node = JsonSerializer.SerializeToNode(metadata)!.AsObject();
        node.Remove(nameof(BackupMetadata.Files));
        return node.ToJsonString();
    }

    private static void InsertFiles(SqliteConnection conn, SqliteTransaction tx, string backupId, IEnumerable<BackupFileEntry> files)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR REPLACE INTO backup_files (backup_id, rel_path, size, mtime_ticks, hash) VALUES ($b, $p, $s, $t, $h);";
        var pb = cmd.Parameters.Add("$b", SqliteType.Text);
        var pp = cmd.Parameters.Add("$p", SqliteType.Text);
        var ps = cmd.Parameters.Add("$s", SqliteType.Integer);
        var pt = cmd.Parameters.Add("$t", SqliteType.Integer);
        var ph = cmd.Parameters.Add("$h", SqliteType.Text);
        pb.Value = backupId;
        foreach (var f in files)
        {
            pp.Value = f.RelativePath;
            ps.Value = f.OriginalSize;
            pt.Value = f.LastModifiedUtc.UtcTicks;
            ph.Value = f.SourceHash;
            cmd.ExecuteNonQuery();
        }
    }

    private static void Exec(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    public async Task SaveAsync(BackupMetadata metadata, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);

        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO backups (backup_id, created_at_utc, status, locked, source, mode, json)
                VALUES ($id, $created, $status, 0, $source, $mode, $json)
                ON CONFLICT(backup_id) DO UPDATE SET
                    created_at_utc = excluded.created_at_utc,
                    status = excluded.status,
                    source = excluded.source,
                    mode = excluded.mode,
                    json = excluded.json;
                """;
            cmd.Parameters.AddWithValue("$id", metadata.BackupId);
            cmd.Parameters.AddWithValue("$created", metadata.CreatedAtUtc.UtcDateTime.ToString("O"));
            cmd.Parameters.AddWithValue("$status", metadata.Status.ToString());
            cmd.Parameters.AddWithValue("$source", metadata.Source);
            cmd.Parameters.AddWithValue("$mode", metadata.BackupMode);
            cmd.Parameters.AddWithValue("$json", SerializeSummary(metadata));
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM backup_files WHERE backup_id = $id;";
            del.Parameters.AddWithValue("$id", metadata.BackupId);
            await del.ExecuteNonQueryAsync(ct);
        }

        InsertFiles(conn, tx, metadata.BackupId, metadata.Files);
        await tx.CommitAsync(ct);
    }

    public async Task<BackupMetadata?> GetAsync(string backupId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT json FROM backups WHERE backup_id = $id;";
        cmd.Parameters.AddWithValue("$id", backupId);
        if (await cmd.ExecuteScalarAsync(ct) is not string json) return null;

        var meta = JsonSerializer.Deserialize<BackupMetadata>(json);
        if (meta is null) return null;

        await using var files = conn.CreateCommand();
        files.CommandText = "SELECT rel_path, size, mtime_ticks, hash FROM backup_files WHERE backup_id = $id ORDER BY rel_path;";
        files.Parameters.AddWithValue("$id", backupId);
        await using var r = await files.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            meta.Files.Add(new BackupFileEntry
            {
                RelativePath = r.GetString(0),
                OriginalSize = r.GetInt64(1),
                LastModifiedUtc = new DateTimeOffset(r.GetInt64(2), TimeSpan.Zero),
                SourceHash = r.GetString(3),
            });
        }
        return meta;
    }

    public async Task<IReadOnlyList<BackupMetadata>> ListAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT json FROM backups ORDER BY created_at_utc DESC;";
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        var list = new List<BackupMetadata>();
        while (await reader.ReadAsync(ct))
        {
            var metadata = JsonSerializer.Deserialize<BackupMetadata>(reader.GetString(0));
            if (metadata is not null) list.Add(metadata);
        }
        return list;
    }

    public async Task<IncrementalBaseline> GetIncrementalBaselineAsync(string source, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);

        string? latestId = null;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT backup_id FROM backups WHERE source=$s AND status='Verified' ORDER BY created_at_utc DESC LIMIT 1;";
            cmd.Parameters.AddWithValue("$s", source);
            latestId = await cmd.ExecuteScalarAsync(ct) as string;
        }
        if (latestId is null) return new IncrementalBaseline();

        // The chain starts at the newest verified FULL backup (it contains every file that existed then);
        // anything older is superseded. Within the chain, the newest entry per path wins. SQLite returns
        // the bare columns of the row holding MAX(created_at_utc) for each group.
        var files = new Dictionary<string, FileFingerprint>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT f.rel_path, f.size, f.mtime_ticks, MAX(b.created_at_utc)
                FROM backup_files f
                JOIN backups b ON b.backup_id = f.backup_id
                WHERE b.source = $s AND b.status = 'Verified'
                  AND b.created_at_utc >= COALESCE(
                        (SELECT MAX(created_at_utc) FROM backups WHERE source = $s AND status = 'Verified' AND mode = 'full'),
                        '')
                GROUP BY f.rel_path;
                """;
            cmd.Parameters.AddWithValue("$s", source);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                files[r.GetString(0)] = new FileFingerprint(r.GetInt64(1), r.GetInt64(2));
            }
        }

        return new IncrementalBaseline { LatestBackupId = latestId, Files = files };
    }

    public async Task DeleteAsync(string backupId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
        await using (var files = conn.CreateCommand())
        {
            files.Transaction = tx;
            files.CommandText = "DELETE FROM backup_files WHERE backup_id = $id;";
            files.Parameters.AddWithValue("$id", backupId);
            await files.ExecuteNonQueryAsync(ct);
        }
        await using (var row = conn.CreateCommand())
        {
            row.Transaction = tx;
            row.CommandText = "DELETE FROM backups WHERE backup_id = $id;";
            row.Parameters.AddWithValue("$id", backupId);
            await row.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    public async Task SetLockedAsync(string backupId, bool locked, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE backups SET locked = $locked WHERE backup_id = $id;";
        cmd.Parameters.AddWithValue("$id", backupId);
        cmd.Parameters.AddWithValue("$locked", locked ? 1 : 0);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<bool> IsLockedAsync(string backupId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT locked FROM backups WHERE backup_id = $id;";
        cmd.Parameters.AddWithValue("$id", backupId);
        var result = await cmd.ExecuteScalarAsync(ct);
        return result is long l && l == 1;
    }

    public async Task<IReadOnlySet<string>> GetLockedIdsAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT backup_id FROM backups WHERE locked = 1;";
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var set = new HashSet<string>();
        while (await r.ReadAsync(ct)) set.Add(r.GetString(0));
        return set;
    }
}
