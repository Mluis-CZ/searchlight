using System.Diagnostics;
using Searchlight.Core.Models;
using Searchlight.Core.Services;
using Xunit.Abstractions;

namespace Searchlight.Tests;

/// <summary>
/// Stress tests at real production scale (374k+ items across multiple locations).
/// Validates the Task.Run search offload is safe under overlapping queries —
/// each query opens its own connection and WAL allows concurrent readers.
/// </summary>
public sealed class StressTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _tempDir;
    private readonly string _dbPath;
    private bool _seeded;

    private SQLiteIndexRepository _indexRepo = null!;
    private SearchRepository _searchRepo = null!;
    private SearchRootService _rootService = null!;
    private SearchService _searchService = null!;

    public StressTests(ITestOutputHelper output)
    {
        _output = output;
        _tempDir = Path.Combine(Path.GetTempPath(), "Searchlight_Stress_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "index.db");
    }

    /// <summary>
    /// Seeds ~374k items across 3 roots — mirrors the reported production shape
    /// (350k-item location + 24k location + a small third one).
    /// </summary>
    private async Task SeedAsync()
    {
        if (_seeded)
        {
            return;
        }

        _indexRepo = new SQLiteIndexRepository(_dbPath);
        _searchRepo = new SearchRepository(_dbPath);
        _rootService = new SearchRootService(_indexRepo);
        _searchService = new SearchService(_searchRepo, _rootService);

        await _indexRepo.InitializeAsync();
        var third = await _rootService.AddRootAsync("Shared Drive", @"E:\Shared");

        const int batchSize = 4_000;
        var batch = new List<FileIndexEntry>(batchSize);
        var sw = Stopwatch.StartNew();
        int total = 0;

        // root 1: 350k items, root 2: 24k items, third: 8k items
        for (int i = 1; i <= 382_000; i++)
        {
            long rootId; string rootPath;
            if (i <= 350_000) { rootId = 1; rootPath = @"\\server\company\PHOTOS"; }
            else if (i <= 374_000) { rootId = 2; rootPath = @"\\server\company\CAD\DRAWINGS"; }
            else { rootId = third.Id; rootPath = @"E:\Shared"; }

            bool isDir = i % 20 == 0;
            string ext = isDir ? string.Empty : (i % 4 == 0 ? ".dwg" : (i % 2 == 0 ? ".pdf" : ".xlsx"));
            string name = isDir
                ? $"folder_{i:D6}"
                : $"part_{i:D6}_rev{i % 9}{ext}";

            batch.Add(new FileIndexEntry
            {
                RootId = rootId,
                Name = name,
                FullPath = $@"{rootPath}\Sub_{i % 500:D4}\{name}",
                ParentPath = $@"{rootPath}\Sub_{i % 500:D4}",
                IsDirectory = isDir,
                Extension = ext,
                Size = isDir ? null : 100_000 + i,
                ModifiedUtc = DateTime.UtcNow
            });
            total++;

            if (batch.Count == batchSize)
            {
                await _indexRepo.UpsertBatchAsync(batch);
                batch.Clear();
            }
        }

        if (batch.Count > 0)
        {
            await _indexRepo.UpsertBatchAsync(batch);
        }

        sw.Stop();
        _seeded = true;
        _output.WriteLine($"[Stress] Seeded {total:N0} items in {sw.Elapsed.TotalSeconds:0.0}s");
    }

    [Fact]
    public async Task LargeScaleIndex_374kItems_SequentialQueriesStayResponsive()
    {
        await SeedAsync();

        _ = await _searchService.SearchAsync("part_3500"); // warm-up

        var queries = new[] { "part_3500", "part_12", "Sub_042", "folder_3", "dwg", "part_999999" };
        double maxMs = 0, totalMs = 0;

        foreach (var q in queries)
        {
            var sw = Stopwatch.StartNew();
            var res = await _searchService.SearchAsync(q);
            sw.Stop();

            _output.WriteLine($"[Stress] '{q}' -> {res.Count} results in {sw.Elapsed.TotalMilliseconds:0.0} ms");
            maxMs = Math.Max(maxMs, sw.Elapsed.TotalMilliseconds);
            totalMs += sw.Elapsed.TotalMilliseconds;
        }

        var avgMs = totalMs / queries.Length;
        _output.WriteLine($"[Stress] Avg {avgMs:0.0} ms, Max {maxMs:0.0} ms at 374k items");
        Assert.True(avgMs < 1_000, $"Expected avg <1000 ms at scale, actual {avgMs:0.0} ms");
    }

    [Fact]
    public async Task OverlappingQueries_AllCompleteWithoutError()
    {
        await SeedAsync();

        // Simulates rapid typing: multiple queries in flight simultaneously —
        // validates each offloaded query safely uses its own connection (WAL)
        var queries = new[] { "part_1", "part_35", "part_350", "folder_", "Sub_0", "dwg", "xlsx", "rev3" };

        var sw = Stopwatch.StartNew();
        var tasks = queries.Select(q => _searchService.SearchAsync(q)).ToArray();
        var results = await Task.WhenAll(tasks);
        sw.Stop();

        _output.WriteLine($"[Stress] 8 overlapping queries finished in {sw.Elapsed.TotalMilliseconds:0.0} ms total");
        Assert.Equal(queries.Length, results.Length);
        Assert.All(results, r => Assert.NotNull(r));
    }

    public void Dispose()
    {
        try
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); // pooled handles keep the 200 MB db file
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
