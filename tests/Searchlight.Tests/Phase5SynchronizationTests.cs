using Searchlight.Core.Models;
using Searchlight.Core.Services;

namespace Searchlight.Tests;

public sealed class Phase5SynchronizationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public Phase5SynchronizationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "Searchlight_Phase5Tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "index.db");
    }

    [Fact]
    public async Task IncrementalSync_ReconcilesUnchangedChangedNewAndMissing_AndRebuildRecreatesIndex()
    {
        var indexRepo = new SQLiteIndexRepository(_dbPath);
        var searchRepo = new SearchRepository(_dbPath);
        var rootService = new SearchRootService(indexRepo);
        var searchService = new SearchService(searchRepo, rootService);
        var scanner = new FileScanner();
        using var coordinator = new IndexingCoordinator(indexRepo, rootService, scanner, batchSize: 100);

        await indexRepo.InitializeAsync();

        var shareDir = Path.Combine(_tempDir, "CAD_DRAWINGS_SHARE");
        Directory.CreateDirectory(shareDir);

        var unchangedFile = Path.Combine(shareDir, "unchanged_001.pdf");
        var changedFile = Path.Combine(shareDir, "changed_002.pdf");
        var deletedFile = Path.Combine(shareDir, "deleted_003.pdf");

        await File.WriteAllBytesAsync(unchangedFile, [1, 2, 3]);
        await File.WriteAllBytesAsync(changedFile, [4, 5]);
        await File.WriteAllBytesAsync(deletedFile, [6, 7, 8]);

        var root = await rootService.AddRootAsync("CAD Test Share", shareDir);
        await coordinator.StartInitialScanAsync(root.Id);

        Assert.Equal(3, await indexRepo.GetIndexedItemCountAsync(root.Id));

        // Modify changedFile (different size & timestamp), delete deletedFile, and add newFile
        await File.WriteAllBytesAsync(changedFile, [4, 5, 9, 10, 11, 12]);
        File.Delete(deletedFile);
        var newFile = Path.Combine(shareDir, "new_quotation_004.xlsx");
        await File.WriteAllBytesAsync(newFile, [99, 100]);

        // Run incremental synchronization
        await coordinator.SynchronizeRootAsync(root.Id);

        Assert.Equal(3, await indexRepo.GetIndexedItemCountAsync(root.Id));

        // Verify deleted file was removed from local FTS5 index
        Assert.Empty(await searchService.SearchAsync("deleted_003", root.Id));

        // Verify new file was inserted into local FTS5 index
        var newResults = await searchService.SearchAsync("new_quotation_004", root.Id);
        Assert.Single(newResults);

        // Verify changed file size was updated in local index
        var changedResults = await searchService.SearchAsync("changed_002", root.Id);
        Assert.Single(changedResults);
        Assert.Equal(6, changedResults[0].Size);

        // Verify Rebuild recreates local index from scratch without deleting source files
        await coordinator.RebuildRootIndexAsync(root.Id);
        Assert.Equal(3, await indexRepo.GetIndexedItemCountAsync(root.Id));
        Assert.True(File.Exists(unchangedFile));
        Assert.True(File.Exists(changedFile));
        Assert.True(File.Exists(newFile));
    }

    [Fact]
    public async Task FileWatcherManager_AndChangeQueue_HandleCreateRenameDelete_InBackground()
    {
        var indexRepo = new SQLiteIndexRepository(_dbPath);
        var searchRepo = new SearchRepository(_dbPath);
        var rootService = new SearchRootService(indexRepo);
        var searchService = new SearchService(searchRepo, rootService);
        var scanner = new FileScanner();
        using var coordinator = new IndexingCoordinator(indexRepo, rootService, scanner, batchSize: 50);
        using var watcherManager = new FileWatcherManager(rootService, coordinator);

        await indexRepo.InitializeAsync();

        var watchDir = Path.Combine(_tempDir, "WATCHED_SHARE");
        Directory.CreateDirectory(watchDir);

        var root = await rootService.AddRootAsync("Watched Share", watchDir);
        await coordinator.StartInitialScanAsync(root.Id);

        watcherManager.StartWatching(root);
        await Task.Delay(150);

        // Create file while watcher is active
        var createdPath = Path.Combine(watchDir, "live_part_777.dwg");
        await File.WriteAllBytesAsync(createdPath, [1, 2, 3, 4, 5]);

        await WaitForConditionAsync(async () =>
            (await searchService.SearchAsync("live_part_777", root.Id)).Count == 1);

        // Rename file
        var renamedPath = Path.Combine(watchDir, "live_part_888_renamed.dwg");
        File.Move(createdPath, renamedPath);

        await WaitForConditionAsync(async () =>
            (await searchService.SearchAsync("live_part_888_renamed", root.Id)).Count == 1 &&
            (await searchService.SearchAsync("live_part_777", root.Id)).Count == 0);

        // Delete file
        File.Delete(renamedPath);

        await WaitForConditionAsync(async () =>
            (await searchService.SearchAsync("live_part_888_renamed", root.Id)).Count == 0);
    }

    [Fact]
    public async Task PeriodicSync_RepairsMissedChanges_AndNetworkOutagePreservesExistingLocalIndex()
    {
        var indexRepo = new SQLiteIndexRepository(_dbPath);
        var searchRepo = new SearchRepository(_dbPath);
        var rootService = new SearchRootService(indexRepo);
        var searchService = new SearchService(searchRepo, rootService);
        var scanner = new FileScanner();

        bool networkOnline = true;
        using var coordinator = new IndexingCoordinator(
            indexRepo,
            rootService,
            scanner,
            batchSize: 50,
            directoryExistsChecker: path => networkOnline && Directory.Exists(path));

        await indexRepo.InitializeAsync();

        // Disable seeded UNC roots so periodic sync focuses on our test root
        await rootService.SetRootEnabledAsync(1, false);
        await rootService.SetRootEnabledAsync(2, false);

        var shareDir = Path.Combine(_tempDir, "PERIODIC_SHARE");
        Directory.CreateDirectory(shareDir);
        var initialFile = Path.Combine(shareDir, "initial_001.pdf");
        await File.WriteAllBytesAsync(initialFile, [10, 20]);

        var root = await rootService.AddRootAsync("Periodic Share", shareDir);
        await coordinator.StartInitialScanAsync(root.Id);
        Assert.Equal(1, await indexRepo.GetIndexedItemCountAsync(root.Id));

        // Add a file without FileSystemWatcher running, then start fast periodic sync (120 ms) to repair missed change
        var missedFile = Path.Combine(shareDir, "repaired_by_periodic_sync.pdf");
        await File.WriteAllBytesAsync(missedFile, [30, 40, 50]);

        coordinator.StartPeriodicSync(TimeSpan.FromMilliseconds(120));

        await WaitForConditionAsync(async () =>
            (await searchService.SearchAsync("repaired_by_periodic_sync", root.Id)).Count == 1);

        coordinator.StopPeriodicSync();

        // Simulate network outage during manual sync: existing local index MUST be preserved
        networkOnline = false;
        await coordinator.SynchronizeRootAsync(root.Id);

        var rootsAfterOutage = await rootService.GetAllRootsAsync();
        var rootAfterOutage = rootsAfterOutage.Single(r => r.Id == root.Id);
        Assert.Equal(SearchRootStatus.Unavailable, rootAfterOutage.Status);
        Assert.Equal(2, await indexRepo.GetIndexedItemCountAsync(root.Id));
        Assert.Single(await searchService.SearchAsync("repaired_by_periodic_sync", root.Id));
    }

    private static async Task WaitForConditionAsync(Func<Task<bool>> predicate, int timeoutMs = 4000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (await predicate())
            {
                return;
            }
            await Task.Delay(60);
        }

        Assert.True(await predicate(), "Timed out waiting for background watcher/periodic sync condition.");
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
