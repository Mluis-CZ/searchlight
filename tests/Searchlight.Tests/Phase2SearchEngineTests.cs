using System.Diagnostics;
using Searchlight.Core.Models;
using Searchlight.Core.Services;

namespace Searchlight.Tests;

public sealed class Phase2SearchEngineTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public Phase2SearchEngineTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "Searchlight_Phase2Tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "index.db");
    }

    [Fact]
    public void ValidateLocalDatabasePath_RejectsUncNetworkPath()
    {
        Assert.Throws<InvalidOperationException>(() =>
            LocalDatabaseConfig.ValidateLocalDatabasePath(@"\\server\company\PHOTOS\index.db"));
    }

    [Fact]
    public async Task SQLiteFts5_InitializesSeedsRoots_AndSynchronizesInsertUpdateDelete()
    {
        var indexRepo = new SQLiteIndexRepository(_dbPath);
        var searchRepo = new SearchRepository(_dbPath);
        var rootService = new SearchRootService(indexRepo);
        var searchService = new SearchService(searchRepo, rootService);

        await indexRepo.InitializeAsync();

        var roots = await rootService.GetAllRootsAsync();
        Assert.Equal(2, roots.Count);
        Assert.Contains(roots, r => r.Name == "Team Photos" && r.Path == @"\\server\company\PHOTOS");
        Assert.Contains(roots, r => r.Name == "CAD Drawings" && r.Path == @"\\server\company\SALES\CAD\PUBLIC\DRAWINGS");

        var entries = new List<FileIndexEntry>
        {
            new()
            {
                RootId = 1,
                Name = "006.0000.00231-367",
                FullPath = @"\\server\company\PHOTOS\006.0000.00231-367",
                ParentPath = @"\\server\company\PHOTOS",
                IsDirectory = true,
                ModifiedUtc = DateTime.UtcNow
            },
            new()
            {
                RootId = 2,
                Name = "006.0000.00231.pdf",
                FullPath = @"\\server\company\SALES\CAD\PUBLIC\DRAWINGS\006.0000.00231.pdf",
                ParentPath = @"\\server\company\SALES\CAD\PUBLIC\DRAWINGS",
                IsDirectory = false,
                Extension = ".pdf",
                Size = 1_420_000,
                ModifiedUtc = DateTime.UtcNow
            },
            new()
            {
                RootId = 2,
                Name = "frame_drawing_ABC.dwg",
                FullPath = @"\\server\company\SALES\CAD\PUBLIC\DRAWINGS\Frames\frame_drawing_ABC.dwg",
                ParentPath = @"\\server\company\SALES\CAD\PUBLIC\DRAWINGS\Frames",
                IsDirectory = false,
                Extension = ".dwg",
                Size = 3_100_000,
                ModifiedUtc = DateTime.UtcNow
            }
        };

        await indexRepo.UpsertBatchAsync(entries);
        Assert.Equal(3, await indexRepo.GetIndexedItemCountAsync());

        // Prefix & part-number token search across all enabled roots
        var results = await searchService.SearchAsync("006.0000.00231");
        Assert.Equal(2, results.Count);

        // Update existing entry via upsert and verify FTS5 trigger reflects the updated name
        entries[2].Name = "frame_drawing_XYZ_rev2.dwg";
        entries[2].Extension = ".dwg";
        await indexRepo.UpsertBatchAsync([entries[2]]);

        var newMatch = await searchService.SearchAsync("XYZ_rev2");
        Assert.Single(newMatch);
        Assert.Equal("frame_drawing_XYZ_rev2.dwg", newMatch[0].Name);

        // Delete by FullPath and verify FTS5 trigger removes the record
        await indexRepo.DeleteByFullPathsAsync([entries[2].FullPath]);
        var afterDelete = await searchService.SearchAsync("XYZ_rev2");
        Assert.Empty(afterDelete);
        var afterDeletePathToken = await searchService.SearchAsync("ABC");
        Assert.Empty(afterDeletePathToken);
    }

    [Fact]
    public async Task DisablingRoot_ExcludesFromGlobalSearch_RetainsIndex_AndTemporaryScopeStillFindsIt()
    {
        var indexRepo = new SQLiteIndexRepository(_dbPath);
        var searchRepo = new SearchRepository(_dbPath);
        var rootService = new SearchRootService(indexRepo);
        var searchService = new SearchService(searchRepo, rootService);

        await indexRepo.InitializeAsync();
        await indexRepo.UpsertBatchAsync(
        [
            new FileIndexEntry
            {
                RootId = 1,
                Name = "006.0000.00231-367",
                FullPath = @"\\server\company\PHOTOS\006.0000.00231-367",
                ParentPath = @"\\server\company\PHOTOS",
                IsDirectory = true
            },
            new FileIndexEntry
            {
                RootId = 2,
                Name = "006.0000.00231.pdf",
                FullPath = @"\\server\company\SALES\CAD\PUBLIC\DRAWINGS\006.0000.00231.pdf",
                ParentPath = @"\\server\company\SALES\CAD\PUBLIC\DRAWINGS",
                IsDirectory = false,
                Extension = ".pdf"
            }
        ]);

        // Disable Root 2 (CAD Drawings)
        await rootService.SetRootEnabledAsync(2, false);

        // Index for Root 2 must still be retained
        Assert.Equal(1, await indexRepo.GetIndexedItemCountAsync(rootId: 2));

        // Global search (all enabled roots) returns only Root 1
        var globalResults = await searchService.SearchAsync("006.0000.00231");
        Assert.Single(globalResults);
        Assert.Equal(1, globalResults[0].RootId);

        // Temporary scope search on Root 2 returns Root 2 results directly from SQLite
        var scopedResults = await searchService.SearchAsync("006.0000.00231", rootId: 2);
        Assert.Single(scopedResults);
        Assert.Equal(2, scopedResults[0].RootId);

        // Re-enabling Root 2 makes it immediately searchable in global search without rescanning
        await rootService.SetRootEnabledAsync(2, true);
        var reEnabledGlobalResults = await searchService.SearchAsync("006.0000.00231");
        Assert.Equal(2, reEnabledGlobalResults.Count);
    }

    [Fact]
    public async Task PerformanceGate_10kIndexedEntries_Fts5QueryCompletesUnder100Ms()
    {
        var indexRepo = new SQLiteIndexRepository(_dbPath);
        var searchRepo = new SearchRepository(_dbPath);
        var rootService = new SearchRootService(indexRepo);
        var searchService = new SearchService(searchRepo, rootService);

        await indexRepo.InitializeAsync();

        var batch = new List<FileIndexEntry>(10_000);
        for (int i = 1; i <= 10_000; i++)
        {
            bool isPhotoRoot = (i % 2 == 0);
            long rootId = isPhotoRoot ? 1 : 2;
            string rootPath = isPhotoRoot ? @"\\server\company\PHOTOS" : @"\\server\company\SALES\CAD\PUBLIC\DRAWINGS";
            string ext = isPhotoRoot ? string.Empty : (i % 3 == 0 ? ".dwg" : ".pdf");
            string name = isPhotoRoot
                ? $"006.0000.{i:D5}-{(i % 400):D3}"
                : $"motor_quotation_{i:D5}{ext}";

            batch.Add(new FileIndexEntry
            {
                RootId = rootId,
                Name = name,
                FullPath = $@"{rootPath}\{name}",
                ParentPath = rootPath,
                IsDirectory = isPhotoRoot,
                Extension = ext,
                Size = isPhotoRoot ? null : 250_000 + i,
                ModifiedUtc = DateTime.UtcNow
            });
        }

        await indexRepo.UpsertBatchAsync(batch);

        // Warm-up query
        _ = await searchService.SearchAsync("006.0000.05432");

        var sw = Stopwatch.StartNew();
        var results = await searchService.SearchAsync("006.0000.0543");
        sw.Stop();

        Assert.NotEmpty(results);
        Assert.True(results.Count <= 50);
        Assert.Equal("006.0000.05430-230", results[0].Name);
        Assert.True(sw.Elapsed.TotalMilliseconds < 100.0, $"Expected <100 ms search latency, actual: {sw.Elapsed.TotalMilliseconds:0.2} ms");
    }

    public void Dispose()
    {
        try
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }
}
