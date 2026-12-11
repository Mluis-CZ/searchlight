using Searchlight.Core.Models;
using Searchlight.Core.Services;

namespace Searchlight.Tests;

/// <summary>
/// The substring fallback has two plans (walk a small scope's rows; scan the NameLower index for a
/// wide one). Both must return exactly the same rows, scope and exclusions included.
/// </summary>
public sealed class SubstringFallbackPlanTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "Searchlight_Fallback_" + Guid.NewGuid().ToString("N"));
    private readonly string _dbPath;

    public SubstringFallbackPlanTests()
    {
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "index.db");
    }

    [Theory]
    [InlineData("232-367")]
    [InlineData("bc_232-3")] // mid-token: only the substring fallback finds it
    [InlineData("ABC_232")] // ASCII case differs from the stored names
    [InlineData("čerp")]     // non-ASCII: matches only the same case, in both plans
    [InlineData("ČERP")]
    public async Task WideAndNarrowPlans_ReturnTheSameRows(string query)
    {
        var indexRepo = new SQLiteIndexRepository(_dbPath);
        await indexRepo.InitializeAsync();
        var rootService = new SearchRootService(indexRepo);
        var a = await rootService.AddRootAsync("A", @"E:\A");
        var b = await rootService.AddRootAsync("B", @"E:\B");
        await indexRepo.UpsertBatchAsync(
        [
            Entry(a.Id, @"E:\A\x\abc_232-367X.pdf"),
            Entry(a.Id, @"E:\A\x\_med_abc_232-367.jpg"),
            Entry(a.Id, @"E:\A\x\Abc_232-367.xmp"),
            Entry(a.Id, @"E:\A\x\čerpadlo-01.dwg"),
            Entry(a.Id, @"E:\A\x\Čerpadlo-02.dwg"),
            Entry(b.Id, @"E:\B\y\abc_232-367-other.pdf"),
            Entry(b.Id, @"E:\B\y\čerpadlo-b.dwg"),
        ]);

        async Task<string[]> Run(int wideScopeRows, long rootId)
        {
            var service = new SearchService(new SearchRepository(_dbPath) { WideScopeRows = wideScopeRows }, rootService)
            {
                GlobalExcludedExtensions = ".xmp",
                GlobalExcludedPrefixes = "_med_",
            };
            var results = await service.SearchAsync(query, rootId);
            return results.Select(r => r.FullPath).Order(StringComparer.Ordinal).ToArray();
        }

        var narrow = await Run(int.MaxValue, a.Id);
        var wide = await Run(1, a.Id);
        Assert.Equal(narrow, wide);
        Assert.All(wide, p => Assert.StartsWith(@"E:\A\", p));
        Assert.DoesNotContain(wide, p => p.EndsWith(".xmp") || p.Contains("_med_"));
        Assert.NotEmpty(wide);
    }

    private static FileIndexEntry Entry(long rootId, string path) => new()
    {
        RootId = rootId,
        Name = Path.GetFileName(path),
        FullPath = path,
        ParentPath = Path.GetDirectoryName(path),
        Extension = Path.GetExtension(path),
        IsDirectory = false,
    };

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); // pooled handles keep the db file
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
