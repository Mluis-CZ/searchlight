using Searchlight.Core.Models;
using Searchlight.Core.Services;
using Xunit.Abstractions;

namespace Searchlight.Tests;

/// <summary>
/// Temporary diagnostic for SQL-level exclusion filtering.
/// </summary>
public sealed class ExclusionDebugTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _tempDir;
    private readonly string _dbPath;

    public ExclusionDebugTests(ITestOutputHelper output)
    {
        _output = output;
        _tempDir = Path.Combine(Path.GetTempPath(), "Searchlight_ExclDbg_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "index.db");
    }

    [Fact]
    public async Task Repository_GlobalExclusions_FilterInSql()
    {
        var indexRepo = new SQLiteIndexRepository(_dbPath);
        var searchRepo = new SearchRepository(_dbPath);
        var rootService = new SearchRootService(indexRepo);
        await indexRepo.InitializeAsync();
        var root = await rootService.AddRootAsync("R", @"E:\Share", excludedExtensions: ".bak", excludedPrefixes: "");

        await indexRepo.UpsertBatchAsync(
        [
            new FileIndexEntry { RootId = root.Id, Name = "006.0000.00232-367.jpg", FullPath = @"E:\Share\P\006.0000.00232-367.jpg", Extension = ".jpg", IsDirectory = false },
            new FileIndexEntry { RootId = root.Id, Name = "_med_006.0000.00232-367.jpg", FullPath = @"E:\Share\P\_med_006.0000.00232-367.jpg", Extension = ".jpg", IsDirectory = false },
            new FileIndexEntry { RootId = root.Id, Name = "_sml_006.0000.00232-367.jpg", FullPath = @"E:\Share\P\_sml_006.0000.00232-367.jpg", Extension = ".jpg", IsDirectory = false },
            new FileIndexEntry { RootId = root.Id, Name = "006.0000.00232-367.xmp", FullPath = @"E:\Share\P\006.0000.00232-367.xmp", Extension = ".xmp", IsDirectory = false },
            new FileIndexEntry { RootId = root.Id, Name = "006.0000.00232-367.pdf", FullPath = @"E:\Share\P\006.0000.00232-367.pdf", Extension = ".pdf", IsDirectory = false },
            new FileIndexEntry { RootId = root.Id, Name = "006.0000.00232-367.dwg", FullPath = @"E:\Share\P\006.0000.00232-367.dwg", Extension = ".dwg", IsDirectory = false },
            new FileIndexEntry { RootId = root.Id, Name = "006.0000.00232-367", FullPath = @"E:\Share\P\006.0000.00232-367", IsDirectory = true },
        ]);

        var searchService = new SearchService(searchRepo, rootService);
        var all = await searchService.SearchAsync("006.0000.00232", root.Id);
        _output.WriteLine($"all: {all.Count} -> {string.Join(",", all.Select(r => r.Name))}");

        searchService.FileTypeFilter = SearchFileTypeFilter.Pdf;
        _ = await searchService.SearchAsync("006.0000.00232", root.Id);
        searchService.FileTypeFilter = SearchFileTypeFilter.All;

        searchService.GlobalExcludedExtensions = ".xmp";
        searchService.GlobalExcludedPrefixes = "_med_, _sml_";
        var clean = await searchService.SearchAsync("006.0000.00232", root.Id);
        _output.WriteLine($"clean: {clean.Count} -> {string.Join(",", clean.Select(r => r.Name))}");
        Assert.Equal(4, clean.Count);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); // pooled handles keep the db file
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
