using System.Diagnostics;
using Searchlight.Core.Models;
using Searchlight.Core.Services;
using Searchlight.Core.ViewModels;
using Xunit.Abstractions;

namespace Searchlight.Tests;

public sealed class Phase7PerformanceBenchmarkTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _tempDir;
    private readonly string _dbPath;

    public Phase7PerformanceBenchmarkTests(ITestOutputHelper output)
    {
        _output = output;
        _tempDir = Path.Combine(Path.GetTempPath(), "Searchlight_Phase7Perf_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "index.db");
    }

    [Fact]
    public async Task RealisticCompanyScale_50kItems_MeetsAllPerformanceAcceptanceCriteria()
    {
        var indexRepo = new SQLiteIndexRepository(_dbPath);
        var searchRepo = new SearchRepository(_dbPath);
        var rootService = new SearchRootService(indexRepo);
        var searchService = new SearchService(searchRepo, rootService);
        var metricsService = new PerformanceMetricsService(indexRepo);

        await indexRepo.InitializeAsync();
        var thirdRoot = await rootService.AddRootAsync("Engineering Archive", @"\\server\company\ENGINEERING\ARCHIVE");

        const int totalItems = 50_000;
        const int batchSize = 2_500;

        var writeSw = Stopwatch.StartNew();
        var batch = new List<FileIndexEntry>(batchSize);

        for (int i = 1; i <= totalItems; i++)
        {
            long rootId = (i % 3) switch
            {
                0 => 1,
                1 => 2,
                _ => thirdRoot.Id
            };

            string rootPath = rootId switch
            {
                1 => @"\\server\company\PHOTOS",
                2 => @"\\server\company\SALES\CAD\PUBLIC\DRAWINGS",
                _ => @"\\server\company\ENGINEERING\ARCHIVE"
            };

            bool isDir = rootId == 1 && (i % 5 == 0);
            string ext = isDir ? string.Empty : (i % 4 == 0 ? ".dwg" : (i % 2 == 0 ? ".pdf" : ".xlsx"));
            string name = rootId == 1
                ? $"006.0000.{i:D5}-{(i % 380):D3}"
                : $"part_{i:D5}_rev{(i % 9)}{ext}";

            batch.Add(new FileIndexEntry
            {
                RootId = rootId,
                Name = name,
                FullPath = $@"{rootPath}\Sub_{(i % 200):D3}\{name}",
                ParentPath = $@"{rootPath}\Sub_{(i % 200):D3}",
                IsDirectory = isDir,
                Extension = ext,
                Size = isDir ? null : 120_000 + i,
                ModifiedUtc = DateTime.UtcNow
            });

            if (batch.Count == batchSize)
            {
                await indexRepo.UpsertBatchAsync(batch);
                batch.Clear();
            }
        }

        if (batch.Count > 0)
        {
            await indexRepo.UpsertBatchAsync(batch);
            batch.Clear();
        }

        writeSw.Stop();
        metricsService.RecordIndexingRun(totalItems, writeSw.Elapsed.TotalMilliseconds);

        // Warm-up local connection pool
        _ = await searchService.SearchAsync("006.0000.25000");

        // Measure multiple realistic queries across all enabled roots and single-root temporary scopes
        var queries = new[]
        {
            "006.0000.42150",
            "006.0000.123",
            "part_3344",
            "dwg",
            "Sub_042"
        };

        double maxQueryMs = 0;
        double totalQueryMs = 0;

        foreach (var q in queries)
        {
            var qSw = Stopwatch.StartNew();
            var res = await searchService.SearchAsync(q);
            qSw.Stop();

            Assert.NotEmpty(res);
            Assert.True(res.Count <= 50);

            maxQueryMs = Math.Max(maxQueryMs, qSw.Elapsed.TotalMilliseconds);
            totalQueryMs += qSw.Elapsed.TotalMilliseconds;
        }

        double avgQueryMs = totalQueryMs / queries.Length;
        metricsService.RecordSearchLatency(avgQueryMs);

        // Measure single-root SQL filtering latency
        var scopedSw = Stopwatch.StartNew();
        var scopedRes = await searchService.SearchAsync("part_334", rootId: 2);
        scopedSw.Stop();
        Assert.NotEmpty(scopedRes);
        Assert.All(scopedRes, r => Assert.Equal(2, r.RootId));

        var snapshot = await metricsService.CaptureSnapshotAsync();
        double dbSizeMb = snapshot.DatabaseSizeBytes / (1024.0 * 1024.0);
        double memMb = snapshot.ManagedMemoryBytes / (1024.0 * 1024.0);

        _output.WriteLine($"[Phase 7 Metrics] Indexed Items:      {snapshot.TotalIndexedItems:N0}");
        _output.WriteLine($"[Phase 7 Metrics] Write Throughput:   {snapshot.LastIndexingThroughputFilesPerSecond:N0} items/sec ({writeSw.Elapsed.TotalMilliseconds:0.0} ms total)");
        _output.WriteLine($"[Phase 7 Metrics] Avg Search Latency: {avgQueryMs:0.00} ms (Max: {maxQueryMs:0.00} ms, Scoped: {scopedSw.Elapsed.TotalMilliseconds:0.00} ms)");
        _output.WriteLine($"[Phase 7 Metrics] Database Footprint: {dbSizeMb:0.00} MB");
        _output.WriteLine($"[Phase 7 Metrics] Managed Memory:     {memMb:0.00} MB");

        Assert.Equal(totalItems, snapshot.TotalIndexedItems);
        Assert.True(avgQueryMs < 100.0, $"Expected average search latency <100 ms, actual: {avgQueryMs:0.2} ms");
        Assert.True(maxQueryMs < 100.0, $"Expected max search latency <100 ms, actual: {maxQueryMs:0.2} ms");
        Assert.True(scopedSw.Elapsed.TotalMilliseconds < 100.0, $"Expected scoped search latency <100 ms, actual: {scopedSw.Elapsed.TotalMilliseconds:0.2} ms");
    }

    [Fact]
    public async Task ConcurrentTypingResponsiveness_DuringActiveBackgroundBatchIndexing_RemainsUnder100Ms()
    {
        var indexRepo = new SQLiteIndexRepository(_dbPath);
        var searchRepo = new SearchRepository(_dbPath);
        var rootService = new SearchRootService(indexRepo);
        var searchService = new SearchService(searchRepo, rootService);
        var vm = new SearchViewModel(searchService, rootService, new NoOpExplorerService())
        {
            DebounceMilliseconds = 0
        };

        await indexRepo.InitializeAsync();

        // Pre-populate Root 1 with 5,000 items so user has immediate results while Root 2 is actively indexing
        var initialBatch = Enumerable.Range(1, 5_000).Select(i => new FileIndexEntry
        {
            RootId = 1,
            Name = $"006.0000.{i:D5}-111",
            FullPath = $@"\\server\company\PHOTOS\006.0000.{i:D5}-111",
            ParentPath = @"\\server\company\PHOTOS",
            IsDirectory = true,
            ModifiedUtc = DateTime.UtcNow
        }).ToList();

        await indexRepo.UpsertBatchAsync(initialBatch);
        await vm.InitializeAsync();

        // Start a background writer inserting 10 batches of 1,000 items into Root 2
        using var cts = new CancellationTokenSource();
        var backgroundIndexingTask = Task.Run(async () =>
        {
            for (int b = 0; b < 10; b++)
            {
                var batch = Enumerable.Range(b * 1000 + 1, 1000).Select(i => new FileIndexEntry
                {
                    RootId = 2,
                    Name = $"concurrent_drawing_{i:D5}.pdf",
                    FullPath = $@"\\server\company\SALES\CAD\PUBLIC\DRAWINGS\concurrent_drawing_{i:D5}.pdf",
                    ParentPath = @"\\server\company\SALES\CAD\PUBLIC\DRAWINGS",
                    IsDirectory = false,
                    Extension = ".pdf",
                    Size = 512_000,
                    ModifiedUtc = DateTime.UtcNow
                }).ToList();

                await indexRepo.UpsertBatchAsync(batch, cts.Token);
                await Task.Delay(15, cts.Token);
            }
        });

        // Simulate user typing keystrokes concurrently while background indexing writes batches
        var keystrokes = new[] { "006", "006.0000", "006.0000.025", "006.0000.0250", "006.0000.02500" };
        foreach (var stroke in keystrokes)
        {
            var strokeSw = Stopwatch.StartNew();
            vm.Query = stroke;
            await vm.ExecuteSearchImmediateAsync();
            strokeSw.Stop();

            Assert.NotEmpty(vm.Results);
            Assert.True(
                strokeSw.Elapsed.TotalMilliseconds < 100.0,
                $"Keystroke '{stroke}' during active indexing took {strokeSw.Elapsed.TotalMilliseconds:0.2} ms (target <100 ms)");
        }

        await backgroundIndexingTask;
        Assert.Equal(15_000, await indexRepo.GetIndexedItemCountAsync());
    }

    private sealed class NoOpExplorerService : IExplorerService
    {
        public bool OpenResult(SearchResult result) => true;
        public bool RevealInExplorer(SearchResult result) => true;
        public bool OpenWithDefaultAssociation(SearchResult result) => true;
        public bool ShowProperties(SearchResult result) => true;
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
