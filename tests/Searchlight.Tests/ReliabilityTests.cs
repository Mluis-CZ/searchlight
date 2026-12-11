using System.Diagnostics;
using Searchlight.Core.Services;
using Microsoft.Extensions.Logging;

namespace Searchlight.Tests;

public sealed class ReliabilityTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "Searchlight_Reliability_" + Guid.NewGuid().ToString("N"));

    public ReliabilityTests() => Directory.CreateDirectory(_tempDir);

    [Fact]
    public void FileLog_WritesLoggerAndTraceLines_ToDailyFile()
    {
        var log = new FileLog(Path.Combine(_tempDir, "logs"));
        log.CreateLogger<ReliabilityTests>().LogWarning("root {Id} unavailable", 7);
        log.Write(LogLevel.Debug, "X", "below min level — dropped");
        log.AttachTraceListener();
        Trace.WriteLine("[SyncPerf] test line");

        var text = File.ReadAllText(log.CurrentFilePath);
        Assert.Contains("WRN ReliabilityTests: root 7 unavailable", text);
        Assert.Contains("[SyncPerf] test line", text);
        Assert.DoesNotContain("dropped", text);
    }

    [Fact]
    public void FileLog_PrunesFilesOlderThanRetention()
    {
        var dir = Path.Combine(_tempDir, "logs2");
        Directory.CreateDirectory(dir);
        var old = Path.Combine(dir, "searchlight-20000101.log");
        File.WriteAllText(old, "old");
        File.SetLastWriteTime(old, DateTime.Now.AddDays(-(FileLog.RetentionDays + 1)));

        _ = new FileLog(dir);

        Assert.False(File.Exists(old));
    }

    [Theory]
    [InlineData(0.0, 25.5)]
    [InlineData(0.5, 30.0)]
    [InlineData(0.999999, 34.5)]
    public void JitteredInterval_StaysWithinFifteenPercent(double random, double expectedMinutes)
    {
        var result = IndexingCoordinator.JitteredInterval(TimeSpan.FromMinutes(30), random);
        Assert.Equal(expectedMinutes, result.TotalMinutes, 2);
    }

    [Fact]
    public async Task Watcher_ForRootThatWasOffline_StartsWhenBack_AndRunsCatchUpSync()
    {
        var dbPath = Path.Combine(_tempDir, "index.db");
        var repo = new SQLiteIndexRepository(dbPath);
        await repo.InitializeAsync();
        var rootService = new SearchRootService(repo);
        using var coordinator = new IndexingCoordinator(repo, rootService, new FileScanner());

        var offlinePath = Path.Combine(_tempDir, "share");
        Directory.CreateDirectory(offlinePath);
        var root = await rootService.AddRootAsync("Share", offlinePath);
        Directory.Delete(offlinePath); // share goes offline before the watcher starts

        using var watchers = new FileWatcherManager(rootService, coordinator, retryInterval: TimeSpan.FromMilliseconds(200));
        watchers.StartWatching(root);
        await Task.Delay(400);

        // Share comes back with files that were created while nobody was watching
        Directory.CreateDirectory(offlinePath);
        await File.WriteAllTextAsync(Path.Combine(offlinePath, "missed-while-offline.pdf"), "x");

        var deadline = DateTime.UtcNow.AddSeconds(15);
        long count = 0;
        while (DateTime.UtcNow < deadline && (count = await repo.GetIndexedItemCountAsync(root.Id)) == 0)
        {
            await Task.Delay(100);
        }
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task ReconcileStaleItem_RemovesStaleSubtree_AndPicksUpInPlaceRename()
    {
        var repo = new SQLiteIndexRepository(Path.Combine(_tempDir, "stale.db"));
        await repo.InitializeAsync();
        var rootService = new SearchRootService(repo);
        using var coordinator = new IndexingCoordinator(repo, rootService, new FileScanner());

        var share = Path.Combine(_tempDir, "share2");
        var drawings = Path.Combine(share, "Drawings");
        var oldFolder = Path.Combine(share, "OldProject");
        Directory.CreateDirectory(drawings);
        Directory.CreateDirectory(Path.Combine(oldFolder, "sub"));
        await File.WriteAllTextAsync(Path.Combine(drawings, "frame_v1.pdf"), "x");
        await File.WriteAllTextAsync(Path.Combine(oldFolder, "sub", "part.dwg"), "x");
        // A sibling whose name shares the prefix must survive the subtree delete
        Directory.CreateDirectory(oldFolder + "Archive");
        var root = await rootService.AddRootAsync("Share2", share);
        await coordinator.StartInitialScanAsync(root.Id);

        // Server-side changes nobody watched: rename in place + folder deleted
        File.Move(Path.Combine(drawings, "frame_v1.pdf"), Path.Combine(drawings, "frame_v2.pdf"));
        Directory.Delete(oldFolder, recursive: true);

        await coordinator.ReconcileStaleItemAsync(root.Id, Path.Combine(drawings, "frame_v1.pdf"));
        await coordinator.ReconcileStaleItemAsync(root.Id, oldFolder);

        var map = await repo.GetRootMetadataMapAsync(root.Id);
        Assert.DoesNotContain(Path.Combine(drawings, "frame_v1.pdf"), map.Keys);
        Assert.Contains(Path.Combine(drawings, "frame_v2.pdf"), map.Keys);
        Assert.DoesNotContain(map.Keys, k => k.StartsWith(oldFolder + "\\", StringComparison.OrdinalIgnoreCase) || k.Equals(oldFolder, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(oldFolder + "Archive", map.Keys);
    }

    [Fact]
    public async Task OfflineRoot_IsNotReprobedOnEveryRootsChanged()
    {
        var repo = new SQLiteIndexRepository(Path.Combine(_tempDir, "probe.db"));
        await repo.InitializeAsync();
        var rootService = new SearchRootService(repo);
        using var coordinator = new IndexingCoordinator(repo, rootService, new FileScanner());
        var root = await rootService.AddRootAsync("Offline", Path.Combine(_tempDir, "does-not-exist"));

        var log = new FileLog(Path.Combine(_tempDir, "probe-logs"), LogLevel.Warning);
        using var watchers = new FileWatcherManager(rootService, coordinator, log.CreateLogger<FileWatcherManager>());
        // Startup burst: several RootsChanged refreshes before the first attempt finishes
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => watchers.RefreshWatchersForEnabledRootsAsync()));
        await Task.Delay(300);
        for (var i = 0; i < 5; i++)
        {
            await watchers.RefreshWatchersForEnabledRootsAsync(); // later status updates
        }
        await Task.Delay(300);

        // The DB also seeds the two default \\server roots — count only this root's attempts
        var attempts = File.ReadAllLines(log.CurrentFilePath)
            .Where(l => l.Contains("Cannot start FileSystemWatcher") && l.Contains(root.Path))
            .ToList();
        Assert.True(attempts.Count == 1, string.Join("\n", attempts));
    }

    public void Dispose()
    {
        try
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }
}
