using System.Globalization;
using Searchlight.Core.Content;
using Searchlight.Core.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Searchlight.Core.Services;

public sealed class SQLiteIndexRepository : ISQLiteIndexRepository
{
    private readonly string _connectionString;
    private readonly ILogger<SQLiteIndexRepository> _logger;

    public string DatabasePath { get; }

    /// <summary>Page cache per write connection, in KB (SQLite cache_size = -N).</summary>
    public int WriteCacheSizeKb { get; init; } = 65536;

    // No index on Name: exact/prefix name probes use NameLower, name sorting is NOCASE (a BINARY
    // index can't serve it) — it only cost ~40 bytes a row.
    private const string FileIndexSecondaryIndexesDdl = """
        CREATE INDEX IF NOT EXISTS IX_FileIndex_ModifiedUtc ON FileIndex(ModifiedUtc);
        """;

    // FullPath is not a column of the FTS index: its words are exactly the words of ParentPath + Name,
    // so it only duplicated them (about a third of the FTS size).
    private const string FileIndexFtsDdl = """
        CREATE VIRTUAL TABLE IF NOT EXISTS FileIndexFts USING fts5(
            Name,
            ParentPath,
            Extension,
            content='FileIndex',
            content_rowid='Id',
            tokenize='unicode61 remove_diacritics 2'
        );
        """;

    // Created by the NameLower migration, not the base schema — kept separate so
    // the schema batch never references a column that may not exist yet.
    private const string FileIndexNameLowerIndexDdl = """
        CREATE INDEX IF NOT EXISTS IX_FileIndex_NameLower ON FileIndex(NameLower);
        CREATE INDEX IF NOT EXISTS IX_FileIndex_Duplicates ON FileIndex(Size, NameLower, RootId) WHERE IsDirectory = 0 AND Size > 0;
        """;

    private const string FileIndexTriggersDdl = """
        CREATE TRIGGER IF NOT EXISTS TR_FileIndex_AI AFTER INSERT ON FileIndex BEGIN
            INSERT INTO FileIndexFts(rowid, Name, ParentPath, Extension)
            VALUES (new.Id, new.Name, COALESCE(new.ParentPath, ''), COALESCE(new.Extension, ''));
        END;

        CREATE TRIGGER IF NOT EXISTS TR_FileIndex_AD AFTER DELETE ON FileIndex BEGIN
            INSERT INTO FileIndexFts(FileIndexFts, rowid, Name, ParentPath, Extension)
            VALUES ('delete', old.Id, old.Name, COALESCE(old.ParentPath, ''), COALESCE(old.Extension, ''));
        END;

        CREATE TRIGGER IF NOT EXISTS TR_FileIndex_AU AFTER UPDATE OF Name, ParentPath, Extension ON FileIndex BEGIN
            INSERT INTO FileIndexFts(FileIndexFts, rowid, Name, ParentPath, Extension)
            VALUES ('delete', old.Id, old.Name, COALESCE(old.ParentPath, ''), COALESCE(old.Extension, ''));
            INSERT INTO FileIndexFts(rowid, Name, ParentPath, Extension)
            VALUES (new.Id, new.Name, COALESCE(new.ParentPath, ''), COALESCE(new.Extension, ''));
        END;
        """;

    private const string DropFileIndexTriggersDdl = """
        DROP TRIGGER IF EXISTS TR_FileIndex_AI;
        DROP TRIGGER IF EXISTS TR_FileIndex_AD;
        DROP TRIGGER IF EXISTS TR_FileIndex_AU;
        """;

    public SQLiteIndexRepository(string? databasePath = null, ILogger<SQLiteIndexRepository>? logger = null)
    {
        DatabasePath = databasePath ?? LocalDatabaseConfig.GetDefaultDatabasePath();
        LocalDatabaseConfig.ValidateLocalDatabasePath(DatabasePath);

        _logger = logger ?? NullLogger<SQLiteIndexRepository>.Instance;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            DefaultTimeout = 10
        }.ToString();
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var dir = Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var pragmaCmd = connection.CreateCommand();
        pragmaCmd.CommandText = $$"""
            PRAGMA busy_timeout = 5000;
            PRAGMA foreign_keys = ON;
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            PRAGMA temp_store = MEMORY;
            PRAGMA cache_size = -{{WriteCacheSizeKb}};
            """;
        await pragmaCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        return connection;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Initializing local SQLite database at {DatabasePath}", DatabasePath);
        try
        {
            await InitializeSchemaAsync(salvagedRoots: null, cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException ex) when (IsCorruption(ex))
        {
            await RecoverFromCorruptionAsync(ex, cancellationToken).ConfigureAwait(false);
        }
        await BackupRootsAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The locations live in the index database; a copy next to it lets a new index keep them
    /// when the database is damaged beyond reading.
    /// </summary>
    private string RootsBackupPath => Path.Combine(Path.GetDirectoryName(DatabasePath) ?? ".", "locations-backup.json");

    private async Task BackupRootsAsync(CancellationToken cancellationToken)
    {
        try
        {
            var rows = new List<Dictionary<string, object?>>();
            await using (var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
            await using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT * FROM SearchRoot;";
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < reader.FieldCount; i++)
                    {
                        row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                    }
                    rows.Add(row);
                }
            }

            var temp = RootsBackupPath + ".tmp";
            // Written by hand: no reflection-based serialization (works trimmed/AOT too)
            await using (var stream = File.Create(temp))
            await using (var json = new System.Text.Json.Utf8JsonWriter(stream))
            {
                json.WriteStartArray();
                foreach (var row in rows)
                {
                    json.WriteStartObject();
                    foreach (var (key, value) in row)
                    {
                        switch (value)
                        {
                            case long n: json.WriteNumber(key, n); break;
                            case double d: json.WriteNumber(key, d); break;
                            case string text: json.WriteString(key, text); break;
                            default: json.WriteNull(key); break;
                        }
                    }
                    json.WriteEndObject();
                }
                json.WriteEndArray();
            }
            File.Move(temp, RootsBackupPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            _logger.LogWarning(ex, "Could not save the locations backup");
        }
    }

    private List<Dictionary<string, object?>> ReadRootsBackup()
    {
        var roots = new List<Dictionary<string, object?>>();
        try
        {
            if (!File.Exists(RootsBackupPath))
            {
                return roots;
            }
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(RootsBackupPath));
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in item.EnumerateObject())
                {
                    row[prop.Name] = prop.Value.ValueKind switch
                    {
                        System.Text.Json.JsonValueKind.Number => prop.Value.GetInt64(),
                        System.Text.Json.JsonValueKind.String => prop.Value.GetString(),
                        _ => null
                    };
                }
                roots.Add(row);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            _logger.LogWarning(ex, "Could not read the locations backup");
            roots.Clear();
        }
        return roots;
    }

    private static bool IsCorruption(SqliteException ex) => ex.SqliteErrorCode is 11 or 26; // SQLITE_CORRUPT, SQLITE_NOTADB

    /// <summary>
    /// The index is disposable, but a damaged file must never stop the app from starting.
    /// Step 1: a torn write-ahead log is the usual cause (crash, full disk) — set it aside and
    /// keep the last checkpointed state if it passes quick_check. Step 2: start a new index,
    /// keeping the user's locations (they live only in this database) so they rescan.
    /// </summary>
    internal async Task RecoverFromCorruptionAsync(SqliteException original, CancellationToken cancellationToken)
    {
        _logger.LogError(original, "Index database is damaged; recovering");
        SqliteConnection.ClearAllPools();
        var asideDir = Path.Combine(Path.GetDirectoryName(DatabasePath) ?? ".", "damaged-index");
        Directory.CreateDirectory(asideDir);
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            var file = DatabasePath + suffix;
            if (File.Exists(file))
            {
                File.Move(file, Path.Combine(asideDir, Path.GetFileName(file)), overwrite: true);
            }
        }

        try
        {
            if (await QuickCheckAsync(cancellationToken).ConfigureAwait(false))
            {
                await InitializeSchemaAsync(salvagedRoots: null, cancellationToken).ConfigureAwait(false);
                _logger.LogWarning("Recovered the index from its last checkpoint (recent changes are re-read by the next sync)");
                return;
            }
        }
        catch (SqliteException ex) when (IsCorruption(ex))
        {
            _logger.LogWarning(ex, "Index still damaged without its write-ahead log");
        }

        var roots = TrySalvageRoots();
        if (roots.Count == 0)
        {
            roots = ReadRootsBackup();
        }
        SqliteConnection.ClearAllPools();
        File.Delete(DatabasePath); // disposable; a damaged copy would only waste disk space
        await InitializeSchemaAsync(roots, cancellationToken).ConfigureAwait(false);
        _logger.LogWarning("Started a new index; kept {Count} location(s), which will be scanned again", roots.Count);
    }

    private async Task<bool> QuickCheckAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA quick_check(1);";
        return string.Equals(Convert.ToString(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture), "ok", StringComparison.Ordinal);
    }

    private List<Dictionary<string, object?>> TrySalvageRoots()
    {
        var roots = new List<Dictionary<string, object?>>();
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT * FROM SearchRoot;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                }
                roots.Add(row);
            }
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Could not read the locations from the damaged index");
            roots.Clear();
        }

        return roots;
    }

    private static async Task RestoreSalvagedRootsAsync(SqliteConnection connection, List<Dictionary<string, object?>> roots, CancellationToken cancellationToken)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var infoCmd = connection.CreateCommand())
        {
            infoCmd.CommandText = "PRAGMA table_info(SearchRoot);";
            await using var reader = await infoCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                columns.Add(reader.GetString(1));
            }
        }

        foreach (var row in roots)
        {
            // Scan state is meaningless in a new index: each location is scanned again.
            row["LastScanUtc"] = null;
            row["LastSuccessfulSyncUtc"] = null;
            row["Status"] = "Ready";
            row["ErrorMessage"] = null;
            var keys = row.Keys.Where(columns.Contains).ToList();
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = $"INSERT OR IGNORE INTO SearchRoot ({string.Join(", ", keys)}) VALUES ({string.Join(", ", keys.Select((_, i) => "$p" + i))});";
            for (int i = 0; i < keys.Count; i++)
            {
                cmd.Parameters.AddWithValue("$p" + i, row[keys[i]] ?? DBNull.Value);
            }
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task InitializeSchemaAsync(List<Dictionary<string, object?>>? salvagedRoots, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS SearchRoot (
                Id INTEGER PRIMARY KEY,
                Name TEXT NOT NULL,
                Path TEXT NOT NULL UNIQUE,
                Enabled INTEGER NOT NULL DEFAULT 1,
                CreatedUtc TEXT NOT NULL,
                LastScanUtc TEXT,
                LastSuccessfulSyncUtc TEXT,
                Status TEXT NOT NULL DEFAULT 'Ready',
                ErrorMessage TEXT,
                ExcludedExtensions TEXT NOT NULL DEFAULT '',
                ExcludedPrefixes TEXT NOT NULL DEFAULT ''
            );

            CREATE TABLE IF NOT EXISTS FileIndex (
                Id INTEGER PRIMARY KEY,
                RootId INTEGER NOT NULL,
                Name TEXT NOT NULL,
                FullPath TEXT NOT NULL UNIQUE,
                ParentPath TEXT,
                IsDirectory INTEGER NOT NULL,
                Extension TEXT,
                Size INTEGER,
                CreatedUtc TEXT,
                ModifiedUtc TEXT,
                LastIndexedUtc TEXT NOT NULL,
                FOREIGN KEY (RootId) REFERENCES SearchRoot(Id) ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS IX_FileIndex_RootId ON FileIndex(RootId);
            """ + FileIndexSecondaryIndexesDdl;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        // Before any trigger is (re)created: an index from 0.2.0 or older has the old FTS layout.
        await EnsureCompactIndexAsync(connection, cancellationToken).ConfigureAwait(false);
        await using (var ftsCmd = connection.CreateCommand())
        {
            ftsCmd.CommandText = FileIndexFtsDdl + FileIndexTriggersDdl;
            await ftsCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // Recover transient statuses left behind if the app was closed mid-sync —
        // persisted 'Syncing'/'Scanning' would otherwise stick in the UI forever.
        await using var resetCmd = connection.CreateCommand();
        resetCmd.CommandText = """
            UPDATE SearchRoot
            SET Status = 'Ready', ErrorMessage = NULL
            WHERE Status IN ('Syncing', 'Scanning');
            """;
        await resetCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        await EnsureSearchRootColumnsAsync(connection, cancellationToken).ConfigureAwait(false);
        await EnsureNameLowerMigrationAsync(connection, cancellationToken).ConfigureAwait(false);
        await EnsureContentSchemaAsync(connection, cancellationToken).ConfigureAwait(false);
        if (salvagedRoots is { Count: > 0 })
        {
            await RestoreSalvagedRootsAsync(connection, salvagedRoots, cancellationToken).ConfigureAwait(false);
        }
        await EnsureDefaultRootsSeededAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// One-time upgrade of an index made by 0.2.0 or older (FTS still has the FullPath column):
    /// drops the unused Name index, removes rows inside folders that are no longer indexed
    /// (system, app data, caches — see <see cref="SystemFolderRules"/>) in one bulk pass instead of
    /// a slow row-by-row sync delete, rebuilds the FTS index without FullPath, then compacts the file
    /// when the disk has room. Search results are unchanged apart from the skipped folders.
    /// </summary>
    private async Task EnsureCompactIndexAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        bool oldLayout = false;
        await using (var infoCmd = connection.CreateCommand())
        {
            infoCmd.CommandText = "SELECT 1 FROM pragma_table_info('FileIndexFts') WHERE name = 'FullPath';";
            oldLayout = await infoCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
        }
        if (!oldLayout)
        {
            return;
        }

        bool hasNameLower;
        await using (var colCmd = connection.CreateCommand())
        {
            colCmd.CommandText = "SELECT 1 FROM pragma_table_info('FileIndex') WHERE name = 'NameLower';";
            hasNameLower = await colCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        _logger.LogInformation("Upgrading the index to the compact layout");
        await using (var dropCmd = connection.CreateCommand())
        {
            // Secondary indexes go too (recreated below): a big purge is far cheaper without them.
            dropCmd.CommandText = DropFileIndexTriggersDdl + """
                DROP TABLE IF EXISTS FileIndexFts;
                DROP INDEX IF EXISTS IX_FileIndex_Name;
                DROP INDEX IF EXISTS IX_FileIndex_ModifiedUtc;
                DROP INDEX IF EXISTS IX_FileIndex_NameLower;
                DROP INDEX IF EXISTS IX_FileIndex_Duplicates;
                """;
            await dropCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var purged = await PurgeSkippedFoldersAsync(connection, cancellationToken).ConfigureAwait(false);
        var purgeMs = sw.ElapsedMilliseconds;

        await using (var ftsCmd = connection.CreateCommand())
        {
            ftsCmd.CommandText = "DROP TABLE IF EXISTS FileIndexFts;" + FileIndexFtsDdl
                + "INSERT INTO FileIndexFts(FileIndexFts) VALUES('rebuild');" + FileIndexTriggersDdl
                + FileIndexSecondaryIndexesDdl + (hasNameLower ? FileIndexNameLowerIndexDdl : string.Empty);
            await ftsCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        var ftsMs = sw.ElapsedMilliseconds - purgeMs;

        var before = new FileInfo(DatabasePath).Length;
        await using (var ckCmd = connection.CreateCommand())
        {
            ckCmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            await ckCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        if (HasRoomToCompact(before))
        {
            await using var vacuumCmd = connection.CreateCommand();
            vacuumCmd.CommandText = "VACUUM;";
            vacuumCmd.CommandTimeout = 0;
            await vacuumCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        _logger.LogInformation(
            "Index upgraded in {Ms} ms (purge {PurgeMs} ms, FTS {FtsMs} ms): removed {Purged} items in skipped folders, {BeforeMb:0} MB -> {AfterMb:0} MB",
            sw.ElapsedMilliseconds, purgeMs, ftsMs, purged, before / 1048576.0, new FileInfo(DatabasePath).Length / 1048576.0);
    }

    /// <summary>VACUUM writes a full copy of the database: only when that leaves a safe margin of free space.</summary>
    private bool HasRoomToCompact(long databaseBytes)
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(DatabasePath))!);
            return drive.AvailableFreeSpace > databaseBytes * 2 + (2L << 30);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Deletes indexed rows (and extracted text) inside folders the scanner now skips. Call with the
    /// FileIndex triggers dropped and rebuild the FTS index afterwards.
    /// </summary>
    private static async Task<int> PurgeSkippedFoldersAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var rootPaths = new Dictionary<long, string>();
        await using (var rootCmd = connection.CreateCommand())
        {
            rootCmd.CommandText = "SELECT Id, Path FROM SearchRoot;";
            await using var reader = await rootCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rootPaths[reader.GetInt64(0)] = reader.GetString(1);
            }
        }

        var keep = new List<long>();
        int purged = 0;
        var skippedByFolder = new Dictionary<(long, string), bool>();
        await using (var rowCmd = connection.CreateCommand())
        {
            rowCmd.CommandText = "SELECT Id, RootId, ParentPath, FullPath FROM FileIndex;";
            await using var reader = await rowCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var rootId = reader.GetInt64(1);
                var skipped = false;
                if (rootPaths.TryGetValue(rootId, out var rootPath))
                {
                    // Files share folders: decide once per folder
                    var folder = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                    if (!skippedByFolder.TryGetValue((rootId, folder), out skipped))
                    {
                        skipped = SystemFolderRules.IsInsideSkippedFolder(reader.GetString(3), rootPath);
                        skippedByFolder[(rootId, folder)] = skipped;
                    }
                }

                if (skipped)
                {
                    purged++;
                }
                else
                {
                    keep.Add(reader.GetInt64(0));
                }
            }
        }

        if (purged == 0)
        {
            return 0;
        }

        // Most of an old whole-profile index can be app data: copying the rows that stay into a fresh
        // table is several times faster than a million single-row deletes through every index.
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var tableCmd = connection.CreateCommand())
        {
            tableCmd.Transaction = tx;
            tableCmd.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'FileIndex';";
            var createSql = (string)(await tableCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
            createSql = System.Text.RegularExpressions.Regex.Replace(
                createSql, @"^CREATE TABLE\s+(IF NOT EXISTS\s+)?""?FileIndex""?", "CREATE TABLE FileIndex_compact",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            tableCmd.CommandText = "CREATE TEMP TABLE KeepIds (Id INTEGER PRIMARY KEY);";
            await tableCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            tableCmd.CommandText = "INSERT INTO KeepIds (Id) VALUES ($id);";
            var pId = tableCmd.Parameters.Add("$id", SqliteType.Integer);
            foreach (var id in keep)
            {
                pId.Value = id;
                await tableCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            tableCmd.Parameters.Clear();

            tableCmd.CommandText = createSql + """
                ;
                INSERT INTO FileIndex_compact SELECT * FROM FileIndex WHERE Id IN (SELECT Id FROM temp.KeepIds);
                DROP TABLE FileIndex;
                ALTER TABLE FileIndex_compact RENAME TO FileIndex;
                CREATE INDEX IF NOT EXISTS IX_FileIndex_RootId ON FileIndex(RootId);
                DROP TABLE temp.KeepIds;
                """;
            await tableCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // Extracted text of files that left the index (its own FTS is kept in sync by TR_FileContent_AD)
        await using (var contentCmd = connection.CreateCommand())
        {
            contentCmd.Transaction = tx;
            contentCmd.CommandText = "SELECT 1 FROM sqlite_master WHERE name = 'FileContent';";
            if (await contentCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null)
            {
                contentCmd.CommandText = "DELETE FROM FileContent WHERE FullPath NOT IN (SELECT FullPath FROM FileIndex);";
                await contentCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return purged;
    }

    /// <summary>
    /// Phase 3: index-backed lowercase name for exact/prefix probes.
    /// Rerunnable: column + index are IF-guarded, backfill only touches NULL rows.
    /// The update trigger is rescoped to FTS columns first so the backfill doesn't
    /// rewrite the entire FTS index row-by-row.
    /// </summary>
    private static async Task EnsureNameLowerMigrationAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var infoCmd = connection.CreateCommand())
        {
            infoCmd.CommandText = "PRAGMA table_info(FileIndex);";
            await using var reader = await infoCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                columns.Add(reader.GetString(1));
            }
        }

        if (!columns.Contains("NameLower"))
        {
            await using var alterCmd = connection.CreateCommand();
            alterCmd.CommandText = "ALTER TABLE FileIndex ADD COLUMN NameLower TEXT;";
            await alterCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var idxCmd = connection.CreateCommand())
        {
            idxCmd.CommandText = FileIndexNameLowerIndexDdl;
            await idxCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // Rescope the update trigger to FTS columns only — a NameLower-only UPDATE
        // must not delete+reinsert FTS rows (853k churn on the backfill).
        await using (var trigCmd = connection.CreateCommand())
        {
            trigCmd.CommandText = "DROP TRIGGER IF EXISTS TR_FileIndex_AU;" + FileIndexTriggersDdl;
            await trigCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // Batched backfill — rerunnable, bounded write transactions
        const int batchSize = 5000;
        while (true)
        {
            await using var fillCmd = connection.CreateCommand();
            fillCmd.CommandText = """
                UPDATE FileIndex
                SET NameLower = lower(Name)
                WHERE Id IN (SELECT Id FROM FileIndex WHERE NameLower IS NULL LIMIT $batch);
                """;
            fillCmd.Parameters.AddWithValue("$batch", batchSize);
            var updated = await fillCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (updated == 0)
            {
                break;
            }
        }

        // Phase 4: fixed bm25 weights for the FTS5 'rank' fast path —
        // ORDER BY rank then streams top-N without a SQL bm25() call per row.
        // Column order: Name=11, ParentPath=4, Extension=4 (the old FullPath column's weight of 1 folded
        // into Name and ParentPath, whose words it repeated: keeps the previous ordering).
        await using (var rankCmd = connection.CreateCommand())
        {
            rankCmd.CommandText = "INSERT INTO FileIndexFts(FileIndexFts, rank) VALUES('rank', 'bm25(11,4,4)');";
            await rankCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task EnsureSearchRootColumnsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var existingColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var infoCmd = connection.CreateCommand())
        {
            infoCmd.CommandText = "PRAGMA table_info(SearchRoot);";
            await using var reader = await infoCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                existingColumns.Add(reader.GetString(1));
            }
        }

        if (!existingColumns.Contains("ExcludedExtensions"))
        {
            await using var alterCmd = connection.CreateCommand();
            alterCmd.CommandText = "ALTER TABLE SearchRoot ADD COLUMN ExcludedExtensions TEXT NOT NULL DEFAULT '';";
            await alterCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!existingColumns.Contains("ExcludedPrefixes"))
        {
            await using var alterCmd = connection.CreateCommand();
            alterCmd.CommandText = "ALTER TABLE SearchRoot ADD COLUMN ExcludedPrefixes TEXT NOT NULL DEFAULT '';";
            await alterCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!existingColumns.Contains("IndexContent"))
        {
            // Text inside files: on for local folders, off for network shares (each PC would pull every file)
            await using var alterCmd = connection.CreateCommand();
            alterCmd.CommandText = """
                ALTER TABLE SearchRoot ADD COLUMN IndexContent INTEGER NOT NULL DEFAULT 0;
                UPDATE SearchRoot SET IndexContent = 1 WHERE Path NOT LIKE '\\%' AND Path NOT LIKE '//%';
                """;
            await alterCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Text extracted from files, keyed by FullPath (not FileIndex.Id) so a root rebuild, which
    /// re-inserts every row with new ids, does not throw away text that is still current.
    /// Rows whose path left FileIndex are purged by <see cref="PurgeOrphanContentAsync"/>; searches
    /// join FileIndex, so an orphan can never surface as a result in between.
    /// </summary>
    private static async Task EnsureContentSchemaAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS FileContent (
                Id INTEGER PRIMARY KEY,
                FullPath TEXT NOT NULL UNIQUE,
                ModifiedUtc TEXT,
                Size INTEGER,
                Status INTEGER NOT NULL,
                ExtractedUtc TEXT NOT NULL
            );

            CREATE VIRTUAL TABLE IF NOT EXISTS FileContentFts USING fts5(
                Body,
                tokenize='unicode61 remove_diacritics 2'
            );

            CREATE TRIGGER IF NOT EXISTS TR_FileContent_AD AFTER DELETE ON FileContent BEGIN
                DELETE FROM FileContentFts WHERE rowid = old.Id;
            END;
            """;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ContentWorkItem>> GetPendingContentAsync(
        long rootId,
        IReadOnlyList<string> extensions,
        int limit,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        var extParams = new List<string>();
        for (var i = 0; i < extensions.Count; i++)
        {
            var name = $"$e{i}";
            extParams.Add(name);
            cmd.Parameters.AddWithValue(name, extensions[i].ToLowerInvariant());
        }
        // Newest first: recently changed documents become searchable before old archives
        cmd.CommandText = $"""
            SELECT f.FullPath, COALESCE(f.Extension, ''), f.Size, f.ModifiedUtc
            FROM FileIndex f
            LEFT JOIN FileContent c ON c.FullPath = f.FullPath
            WHERE f.RootId = $rootId
              AND f.IsDirectory = 0
              AND lower(f.Extension) IN ({string.Join(", ", extParams)})
              AND f.Name NOT LIKE '~$%'
              AND (c.Id IS NULL OR c.ModifiedUtc IS NOT f.ModifiedUtc OR c.Size IS NOT f.Size)
            ORDER BY f.ModifiedUtc DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$rootId", rootId);
        cmd.Parameters.AddWithValue("$limit", limit);

        var list = new List<ContentWorkItem>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new ContentWorkItem(
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetInt64(2),
                reader.IsDBNull(3) ? null : reader.GetString(3)));
        }
        return list;
    }

    public async Task SaveContentBatchAsync(IReadOnlyList<ContentRecord> records, CancellationToken cancellationToken = default)
    {
        if (records.Count == 0)
        {
            return;
        }

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        await using var upsert = connection.CreateCommand();
        upsert.Transaction = tx;
        upsert.CommandText = """
            INSERT INTO FileContent (FullPath, ModifiedUtc, Size, Status, ExtractedUtc)
            VALUES ($path, $modified, $size, $status, $now)
            ON CONFLICT(FullPath) DO UPDATE SET
                ModifiedUtc = excluded.ModifiedUtc,
                Size = excluded.Size,
                Status = excluded.Status,
                ExtractedUtc = excluded.ExtractedUtc
            RETURNING Id;
            """;
        var pPath = upsert.Parameters.Add("$path", SqliteType.Text);
        var pModified = upsert.Parameters.Add("$modified", SqliteType.Text);
        var pSize = upsert.Parameters.Add("$size", SqliteType.Integer);
        var pStatus = upsert.Parameters.Add("$status", SqliteType.Integer);
        upsert.Parameters.AddWithValue("$now", now);

        await using var clearFts = connection.CreateCommand();
        clearFts.Transaction = tx;
        clearFts.CommandText = "DELETE FROM FileContentFts WHERE rowid = $id;";
        var pClearId = clearFts.Parameters.Add("$id", SqliteType.Integer);

        await using var insertFts = connection.CreateCommand();
        insertFts.Transaction = tx;
        insertFts.CommandText = "INSERT INTO FileContentFts(rowid, Body) VALUES ($id, $body);";
        var pInsertId = insertFts.Parameters.Add("$id", SqliteType.Integer);
        var pBody = insertFts.Parameters.Add("$body", SqliteType.Text);

        foreach (var record in records)
        {
            pPath.Value = record.FullPath;
            pModified.Value = (object?)record.ModifiedUtc ?? DBNull.Value;
            pSize.Value = (object?)record.Size ?? DBNull.Value;
            pStatus.Value = (int)record.Status;
            var id = Convert.ToInt64(await upsert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);

            pClearId.Value = id;
            await clearFts.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (record.Status == ContentStatus.Indexed && record.Text.Length > 0)
            {
                pInsertId.Value = id;
                pBody.Value = record.Text;
                await insertFts.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> PurgeOrphanContentAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            DELETE FROM FileContent
            WHERE NOT EXISTS (SELECT 1 FROM FileIndex f WHERE f.FullPath = FileContent.FullPath);
            """;
        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Drops the text of every file under a root (index-text switched off for it).</summary>
    public async Task DeleteRootContentAsync(long rootId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            DELETE FROM FileContent
            WHERE FullPath IN (SELECT FullPath FROM FileIndex WHERE RootId = $rootId);
            """;
        cmd.Parameters.AddWithValue("$rootId", rootId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<long> GetIndexedContentCountAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(1) FROM FileContent WHERE Status = 0;";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    public async Task SetRootIndexContentAsync(long rootId, bool indexContent, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE SearchRoot SET IndexContent = $value WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$value", indexContent ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", rootId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await BackupRootsAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task EnsureDefaultRootsSeededAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var countCmd = connection.CreateCommand();
        countCmd.CommandText = "SELECT COUNT(1) FROM SearchRoot;";
        var count = Convert.ToInt64(await countCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
        if (count > 0)
        {
            return;
        }

        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var root in SearchRoot.GetInitialDefaultRoots())
        {
            await using var insertCmd = connection.CreateCommand();
            insertCmd.Transaction = tx;
            insertCmd.CommandText = """
                INSERT INTO SearchRoot (Name, Path, Enabled, CreatedUtc, Status)
                VALUES ($name, $path, $enabled, $createdUtc, $status);
                """;
            insertCmd.Parameters.AddWithValue("$name", root.Name);
            insertCmd.Parameters.AddWithValue("$path", root.Path);
            insertCmd.Parameters.AddWithValue("$enabled", root.Enabled ? 1 : 0);
            insertCmd.Parameters.AddWithValue("$createdUtc", root.CreatedUtc.ToString("O", CultureInfo.InvariantCulture));
            insertCmd.Parameters.AddWithValue("$status", root.Status.ToString());
            await insertCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SearchRoot>> GetRootsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT
                r.Id,
                r.Name,
                r.Path,
                r.Enabled,
                r.CreatedUtc,
                r.LastScanUtc,
                r.LastSuccessfulSyncUtc,
                r.Status,
                r.ErrorMessage,
                (SELECT COUNT(1) FROM FileIndex f WHERE f.RootId = r.Id) AS IndexedItemCount,
                COALESCE(r.ExcludedExtensions, ''),
                COALESCE(r.ExcludedPrefixes, ''),
                r.IndexContent
            FROM SearchRoot r
            ORDER BY r.Id ASC;
            """;

        var list = new List<SearchRoot>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(ReadSearchRoot(reader));
        }

        return list;
    }

    public async Task<SearchRoot?> GetRootByIdAsync(long rootId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT
                r.Id,
                r.Name,
                r.Path,
                r.Enabled,
                r.CreatedUtc,
                r.LastScanUtc,
                r.LastSuccessfulSyncUtc,
                r.Status,
                r.ErrorMessage,
                (SELECT COUNT(1) FROM FileIndex f WHERE f.RootId = r.Id) AS IndexedItemCount,
                COALESCE(r.ExcludedExtensions, ''),
                COALESCE(r.ExcludedPrefixes, ''),
                r.IndexContent
            FROM SearchRoot r
            WHERE r.Id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", rootId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return ReadSearchRoot(reader);
        }

        return null;
    }

    private static SearchRoot ReadSearchRoot(SqliteDataReader reader) =>
        new()
        {
            Id = reader.GetInt64(0),
            Name = reader.GetString(1),
            Path = reader.GetString(2),
            Enabled = reader.GetInt64(3) != 0,
            CreatedUtc = ParseUtcDate(reader.GetString(4)) ?? DateTime.UtcNow,
            LastScanUtc = reader.IsDBNull(5) ? null : ParseUtcDate(reader.GetString(5)),
            LastSuccessfulSyncUtc = reader.IsDBNull(6) ? null : ParseUtcDate(reader.GetString(6)),
            Status = !reader.IsDBNull(7) && Enum.TryParse<SearchRootStatus>(reader.GetString(7), ignoreCase: true, out var status)
                ? status
                : SearchRootStatus.Ready,
            ErrorMessage = reader.IsDBNull(8) ? null : reader.GetString(8),
            IndexedItemCount = reader.IsDBNull(9) ? 0 : reader.GetInt64(9),
            ExcludedExtensions = reader.FieldCount > 10 && !reader.IsDBNull(10) ? reader.GetString(10) : string.Empty,
            ExcludedPrefixes = reader.FieldCount > 11 && !reader.IsDBNull(11) ? reader.GetString(11) : string.Empty,
            IndexContent = reader.FieldCount > 12 && !reader.IsDBNull(12) && reader.GetInt64(12) != 0
        };

    public async Task<SearchRoot> InsertRootAsync(SearchRoot root, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(root);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO SearchRoot (Name, Path, Enabled, CreatedUtc, LastScanUtc, LastSuccessfulSyncUtc, Status, ErrorMessage, ExcludedExtensions, ExcludedPrefixes, IndexContent)
            VALUES ($name, $path, $enabled, $createdUtc, $lastScanUtc, $lastSyncUtc, $status, $errorMessage, $excludedExt, $excludedPrefixes, $indexContent);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$name", root.Name);
        cmd.Parameters.AddWithValue("$path", root.Path);
        cmd.Parameters.AddWithValue("$enabled", root.Enabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$createdUtc", root.CreatedUtc.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$lastScanUtc", (object?)root.LastScanUtc?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$lastSyncUtc", (object?)root.LastSuccessfulSyncUtc?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$status", root.Status.ToString());
        cmd.Parameters.AddWithValue("$errorMessage", (object?)root.ErrorMessage ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$excludedExt", root.ExcludedExtensions ?? string.Empty);
        cmd.Parameters.AddWithValue("$excludedPrefixes", root.ExcludedPrefixes ?? string.Empty);
        cmd.Parameters.AddWithValue("$indexContent", root.IndexContent ? 1 : 0);

        var id = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
        root.Id = id;
        await BackupRootsAsync(cancellationToken).ConfigureAwait(false);
        return root;
    }

    public Task UpdateRootAsync(long rootId, string name, string path, CancellationToken cancellationToken = default)
        => UpdateRootAsync(rootId, name, path, string.Empty, string.Empty, cancellationToken);

    public async Task UpdateRootAsync(
        long rootId,
        string name,
        string path,
        string excludedExtensions,
        string excludedPrefixes,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE SearchRoot
                SET Name = $name,
                    Path = $path,
                    ExcludedExtensions = $excludedExt,
                    ExcludedPrefixes = $excludedPrefixes
                WHERE Id = $id;
                """;
            cmd.Parameters.AddWithValue("$name", name.Trim());
            cmd.Parameters.AddWithValue("$path", path.Trim());
            cmd.Parameters.AddWithValue("$excludedExt", excludedExtensions?.Trim() ?? string.Empty);
            cmd.Parameters.AddWithValue("$excludedPrefixes", excludedPrefixes?.Trim() ?? string.Empty);
            cmd.Parameters.AddWithValue("$id", rootId);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // Immediately purge any already-indexed files in this root that match the newly configured exclusions
        var extSet = SearchRoot.ParseExtensionList(excludedExtensions);
        foreach (var ext in extSet)
        {
            await using var delExtCmd = connection.CreateCommand();
            delExtCmd.Transaction = tx;
            delExtCmd.CommandText = "DELETE FROM FileIndex WHERE RootId = $rootId AND IsDirectory = 0 AND LOWER(Extension) = LOWER($ext);";
            delExtCmd.Parameters.AddWithValue("$rootId", rootId);
            delExtCmd.Parameters.AddWithValue("$ext", ext);
            await delExtCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var prefixList = SearchRoot.ParsePrefixList(excludedPrefixes);
        foreach (var prefix in prefixList)
        {
            await using var delPrefixCmd = connection.CreateCommand();
            delPrefixCmd.Transaction = tx;
            delPrefixCmd.CommandText = "DELETE FROM FileIndex WHERE RootId = $rootId AND IsDirectory = 0 AND LOWER(Name) LIKE LOWER($prefix);";
            delPrefixCmd.Parameters.AddWithValue("$rootId", rootId);
            delPrefixCmd.Parameters.AddWithValue("$prefix", prefix + "%");
            await delPrefixCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        await BackupRootsAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetRootEnabledAsync(long rootId, bool enabled, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        // Rule 9: Disabling a root does NOT delete its index
        cmd.CommandText = "UPDATE SearchRoot SET Enabled = $enabled WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$enabled", enabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", rootId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await BackupRootsAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateRootStatusAsync(
        long rootId,
        SearchRootStatus status,
        string? errorMessage = null,
        DateTime? lastScanUtc = null,
        DateTime? lastSyncUtc = null,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE SearchRoot
            SET Status = $status,
                ErrorMessage = $errorMessage,
                LastScanUtc = COALESCE($lastScanUtc, LastScanUtc),
                LastSuccessfulSyncUtc = COALESCE($lastSyncUtc, LastSuccessfulSyncUtc)
            WHERE Id = $id;
            """;
        cmd.Parameters.AddWithValue("$status", status.ToString());
        cmd.Parameters.AddWithValue("$errorMessage", (object?)errorMessage ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$lastScanUtc", (object?)lastScanUtc?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$lastSyncUtc", (object?)lastSyncUtc?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$id", rootId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteRootAndIndexAsync(long rootId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using (var delContentCmd = connection.CreateCommand())
        {
            delContentCmd.Transaction = tx;
            delContentCmd.CommandText = "DELETE FROM FileContent WHERE FullPath IN (SELECT FullPath FROM FileIndex WHERE RootId = $rootId);";
            delContentCmd.Parameters.AddWithValue("$rootId", rootId);
            await delContentCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var delFilesCmd = connection.CreateCommand())
        {
            delFilesCmd.Transaction = tx;
            delFilesCmd.CommandText = "DELETE FROM FileIndex WHERE RootId = $rootId;";
            delFilesCmd.Parameters.AddWithValue("$rootId", rootId);
            await delFilesCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var delRootCmd = connection.CreateCommand())
        {
            delRootCmd.Transaction = tx;
            delRootCmd.CommandText = "DELETE FROM SearchRoot WHERE Id = $rootId;";
            delRootCmd.Parameters.AddWithValue("$rootId", rootId);
            await delRootCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        await BackupRootsAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<Dictionary<string, IndexedFileMetadata>> GetRootMetadataMapAsync(
        long rootId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT FullPath, IsDirectory, Size, ModifiedUtc
            FROM FileIndex
            WHERE RootId = $rootId;
            """;
        cmd.Parameters.AddWithValue("$rootId", rootId);

        var map = new Dictionary<string, IndexedFileMetadata>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var fullPath = reader.GetString(0);
            var isDirectory = reader.GetInt64(1) != 0;
            long? size = reader.IsDBNull(2) ? null : reader.GetInt64(2);
            DateTime? modifiedUtc = reader.IsDBNull(3) ? null : ParseStoredUtcDate(reader.GetString(3));
            map[fullPath] = new IndexedFileMetadata(fullPath, isDirectory, size, modifiedUtc);
        }

        return map;
    }

    /// <summary>
    /// Fast path for dates this repository wrote itself (round-trip "O" format); falls
    /// back to the lenient parser for anything else. Runs once per indexed row on sync.
    /// </summary>
    private static DateTime? ParseStoredUtcDate(string value)
    {
        return DateTime.TryParseExact(value, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed.Kind == DateTimeKind.Utc ? parsed : parsed.ToUniversalTime()
            : ParseUtcDate(value);
    }

    public async Task UpsertBatchAsync(IReadOnlyList<FileIndexEntry> entries, CancellationToken cancellationToken = default)
    {
        if (entries.Count == 0)
        {
            return;
        }

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO FileIndex (
                RootId, Name, FullPath, ParentPath, IsDirectory, Extension, Size, CreatedUtc, ModifiedUtc, LastIndexedUtc, NameLower
            )
            VALUES (
                $rootId, $name, $fullPath, $parentPath, $isDirectory, $extension, $size, $createdUtc, $modifiedUtc, $lastIndexedUtc, lower($name)
            )
            ON CONFLICT(FullPath) DO UPDATE SET
                RootId = excluded.RootId,
                Name = excluded.Name,
                NameLower = lower(excluded.Name),
                ParentPath = excluded.ParentPath,
                IsDirectory = excluded.IsDirectory,
                Extension = excluded.Extension,
                Size = excluded.Size,
                CreatedUtc = excluded.CreatedUtc,
                ModifiedUtc = excluded.ModifiedUtc,
                LastIndexedUtc = excluded.LastIndexedUtc;
            """;

        var pRootId = cmd.Parameters.Add("$rootId", SqliteType.Integer);
        var pName = cmd.Parameters.Add("$name", SqliteType.Text);
        var pFullPath = cmd.Parameters.Add("$fullPath", SqliteType.Text);
        var pParentPath = cmd.Parameters.Add("$parentPath", SqliteType.Text);
        var pIsDirectory = cmd.Parameters.Add("$isDirectory", SqliteType.Integer);
        var pExtension = cmd.Parameters.Add("$extension", SqliteType.Text);
        var pSize = cmd.Parameters.Add("$size", SqliteType.Integer);
        var pCreatedUtc = cmd.Parameters.Add("$createdUtc", SqliteType.Text);
        var pModifiedUtc = cmd.Parameters.Add("$modifiedUtc", SqliteType.Text);
        var pLastIndexedUtc = cmd.Parameters.Add("$lastIndexedUtc", SqliteType.Text);

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            pRootId.Value = entry.RootId;
            pName.Value = entry.Name;
            pFullPath.Value = entry.FullPath;
            pParentPath.Value = (object?)entry.ParentPath ?? DBNull.Value;
            pIsDirectory.Value = entry.IsDirectory ? 1 : 0;
            pExtension.Value = (object?)entry.Extension ?? DBNull.Value;
            pSize.Value = (object?)entry.Size ?? DBNull.Value;
            pCreatedUtc.Value = (object?)entry.CreatedUtc?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value;
            pModifiedUtc.Value = (object?)entry.ModifiedUtc?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value;
            pLastIndexedUtc.Value = entry.LastIndexedUtc.ToString("O", CultureInfo.InvariantCulture);

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteByFullPathsAsync(IReadOnlyList<string> fullPaths, CancellationToken cancellationToken = default)
    {
        if (fullPaths.Count == 0)
        {
            return;
        }

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM FileIndex WHERE FullPath = $fullPath;";
        var pFullPath = cmd.Parameters.Add("$fullPath", SqliteType.Text);

        foreach (var path in fullPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            pFullPath.Value = path;
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteSubtreeAsync(string fullPath, CancellationToken cancellationToken = default)
    {
        var path = fullPath.TrimEnd('\\', '/');
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        // Range on the UNIQUE(FullPath) index: everything starting with "path\" sorts
        // between "path\" and "path]" (']' is the code point right after '\').
        cmd.CommandText = """
            DELETE FROM FileIndex
            WHERE FullPath = $path OR (FullPath >= $lo AND FullPath < $hi);
            """;
        cmd.Parameters.AddWithValue("$path", path);
        cmd.Parameters.AddWithValue("$lo", path + "\\");
        cmd.Parameters.AddWithValue("$hi", path + "]");
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteByRootIdAsync(long rootId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM FileIndex WHERE RootId = $rootId;";
        cmd.Parameters.AddWithValue("$rootId", rootId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Drops FTS maintenance triggers and secondary FileIndex indexes so a bulk
    /// rebuild can insert without per-row FTS/index churn. MUST be paired with
    /// <see cref="EndBulkIndexLoadAsync"/> — triggers and indexes are also
    /// recreated (IF NOT EXISTS) by <see cref="InitializeAsync"/> on next startup,
    /// so a mid-rebuild crash self-heals.
    /// </summary>
    public async Task BeginBulkIndexLoadAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            DROP TRIGGER IF EXISTS TR_FileIndex_AI;
            DROP TRIGGER IF EXISTS TR_FileIndex_AD;
            DROP TRIGGER IF EXISTS TR_FileIndex_AU;
            DROP INDEX IF EXISTS IX_FileIndex_ModifiedUtc;
            DROP INDEX IF EXISTS IX_FileIndex_NameLower;
            DROP INDEX IF EXISTS IX_FileIndex_Duplicates;
            """;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Recreates secondary indexes and triggers, then rebuilds the FTS index in one
    /// bulk pass (far cheaper than 855k trigger-driven row updates). Triggers are
    /// restored BEFORE the FTS rebuild so any concurrent writer that commits after
    /// this point maintains FTS itself, and anything committed earlier is covered
    /// by the rebuild.
    /// </summary>
    public async Task EndBulkIndexLoadAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = FileIndexSecondaryIndexesDdl + FileIndexNameLowerIndexDdl + FileIndexTriggersDdl + """
            INSERT INTO FileIndexFts(FileIndexFts) VALUES('rebuild');
            PRAGMA wal_checkpoint(TRUNCATE);
            """;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<long> GetIndexedItemCountAsync(long? rootId = null, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        if (rootId.HasValue)
        {
            cmd.CommandText = "SELECT COUNT(1) FROM FileIndex WHERE RootId = $rootId;";
            cmd.Parameters.AddWithValue("$rootId", rootId.Value);
        }
        else
        {
            cmd.CommandText = "SELECT COUNT(1) FROM FileIndex;";
        }

        var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    public async Task<(long TotalIndexedItems, double DatabaseSizeMegabytes)> OptimizeIndexAsync(CancellationToken cancellationToken = default)
    {
        await using (var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO FileIndexFts(FileIndexFts) VALUES('optimize');
                PRAGMA wal_checkpoint(TRUNCATE);
                PRAGMA optimize;
                """;
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var totalItems = await GetIndexedItemCountAsync(null, cancellationToken).ConfigureAwait(false);
        long totalBytes = 0;
        foreach (var path in new[] { DatabasePath, DatabasePath + "-wal", DatabasePath + "-shm" })
        {
            if (File.Exists(path))
            {
                try { totalBytes += new FileInfo(path).Length; } catch { }
            }
        }

        var mb = Math.Round(totalBytes / (1024.0 * 1024.0), 2);
        return (totalItems, mb);
    }

    internal static DateTime? ParseUtcDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;
    }
}
