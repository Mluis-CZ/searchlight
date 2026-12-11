using Microsoft.Data.Sqlite;
using Searchlight.Core.Models;
using Searchlight.Core.Services;
using Xunit;

namespace Searchlight.Tests;

/// <summary>A damaged index file must never stop the app from starting (the index is disposable).</summary>
public sealed class IndexRecoveryTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "sl-recovery-" + Guid.NewGuid().ToString("N"));

    public IndexRecoveryTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private async Task<string> CreateIndexWithRootAsync(int files)
    {
        var db = Path.Combine(_tempDir, "index.db");
        var repo = new SQLiteIndexRepository(db);
        await repo.InitializeAsync();
        var root = await new SearchRootService(repo).AddRootAsync("My Files", @"D:\Work");
        var entries = Enumerable.Range(0, files).Select(i => new FileIndexEntry
        {
            RootId = root.Id,
            Name = $"drawing-{i:D6}-with-a-longer-name.dwg",
            FullPath = $@"D:\Work\folder-{i % 50}\drawing-{i:D6}-with-a-longer-name.dwg",
            ParentPath = $@"D:\Work\folder-{i % 50}",
            Extension = ".dwg",
            Size = i,
            LastIndexedUtc = DateTime.UtcNow
        }).ToList();
        await repo.UpsertBatchAsync(entries);
        await using (var c = new SqliteConnection($"Data Source={db}"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        return db;
    }

    [Fact]
    public async Task GarbageFile_StartsNewIndex()
    {
        var db = Path.Combine(_tempDir, "index.db");
        await File.WriteAllBytesAsync(db, Enumerable.Repeat((byte)0x5A, 8192).ToArray());

        var repo = new SQLiteIndexRepository(db);
        await repo.InitializeAsync();

        Assert.Equal(0, await repo.GetIndexedItemCountAsync());
    }

    [Fact]
    public async Task UnreadableFile_RestoresLocationsFromBackup()
    {
        var db = await CreateIndexWithRootAsync(10);
        foreach (var f in Directory.GetFiles(_tempDir, "index.db*"))
        {
            File.Delete(f);
        }
        await File.WriteAllBytesAsync(db, Enumerable.Repeat((byte)0x5A, 8192).ToArray());

        var repo = new SQLiteIndexRepository(db);
        await repo.InitializeAsync();

        Assert.Contains(await repo.GetRootsAsync(), r => r.Path == @"D:\Work" && r.Name == "My Files");
        Assert.Equal(0, await repo.GetIndexedItemCountAsync());
    }

    [Fact]
    public async Task DamagedFilePages_KeepLocations_AndStartNewIndex()
    {
        var db = await CreateIndexWithRootAsync(20000);
        var length = new FileInfo(db).Length;
        await using (var fs = new FileStream(db, FileMode.Open, FileAccess.Write))
        {
            // Wreck the second half (FileIndex/FTS pages); the small SearchRoot table sits near the start.
            fs.Position = length / 2;
            var junk = Enumerable.Repeat((byte)0xA7, (int)(length / 2 - 4096)).ToArray();
            await fs.WriteAsync(junk);
        }

        // Where damage surfaces depends on which pages startup touches; drive the recovery directly.
        var repo = new SQLiteIndexRepository(db);
        await repo.RecoverFromCorruptionAsync(new SqliteException("test", 11), CancellationToken.None);

        var roots = await repo.GetRootsAsync();
        Assert.Contains(roots, r => r.Path == @"D:\Work" && r.Name == "My Files" && r.LastScanUtc is null);
        Assert.Equal(0, await repo.GetIndexedItemCountAsync());
    }

    [Fact]
    public async Task DamagedWriteAheadLog_KeepsLastCheckpoint()
    {
        var db = await CreateIndexWithRootAsync(500);
        // A WAL with a valid magic number but garbage frames — what a torn write leaves behind.
        var wal = new byte[32 + 24 + 4096];
        new byte[] { 0x37, 0x7f, 0x06, 0x82, 0x00, 0x2d, 0xe2, 0x18, 0, 0, 0x10, 0 }.CopyTo(wal, 0);
        Random.Shared.NextBytes(wal.AsSpan(12));
        await File.WriteAllBytesAsync(db + "-wal", wal);

        var repo = new SQLiteIndexRepository(db);
        await repo.InitializeAsync();

        Assert.Equal(500, await repo.GetIndexedItemCountAsync());
    }
}
