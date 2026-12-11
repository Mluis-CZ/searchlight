using Searchlight.Core.Models;
using Searchlight.Core.Services;

namespace Searchlight.Tests;

public sealed class SearchRefinementTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "Searchlight_Refine_" + Guid.NewGuid().ToString("N"));

    public SearchRefinementTests() => Directory.CreateDirectory(_tempDir);

    private async Task<(SearchRepository Repo, long RootId)> SeedAsync()
    {
        var db = Path.Combine(_tempDir, "index.db");
        var index = new SQLiteIndexRepository(db);
        await index.InitializeAsync();
        var root = await new SearchRootService(index).AddRootAsync("Share", @"\\server\share");
        var now = DateTime.UtcNow;
        FileIndexEntry E(string name, double daysAgo, long size) => new()
        {
            RootId = root.Id,
            Name = name,
            FullPath = @"\\server\share\" + name,
            ParentPath = @"\\server\share",
            Extension = ".pdf",
            Size = size,
            ModifiedUtc = now.AddDays(-daysAgo),
            CreatedUtc = now.AddDays(-daysAgo),
            LastIndexedUtc = now
        };
        await index.UpsertBatchAsync(
        [
            E("report b.pdf", 0, 300),      // today (now: 0.01 days failed in the first 15 min after midnight)
            E("report a.pdf", 3, 100),      // this week
            E("report c.pdf", 40, 900),     // older than a month
        ]);
        return (new SearchRepository(db), root.Id);
    }

    private static async Task<List<string>> NamesAsync(SearchRepository repo, long rootId, SearchRefinement refinement)
        => (await repo.SearchPageAsync("report", [rootId], 50, 0, SearchFileTypeFilter.All, null, null, null, refinement))
            .Items.Select(r => r.Name).ToList();

    [Fact]
    public async Task SortOrders_AreAppliedInSql()
    {
        var (repo, rootId) = await SeedAsync();
        Assert.Equal(["report a.pdf", "report b.pdf", "report c.pdf"], await NamesAsync(repo, rootId, new(SearchSortOrder.Name)));
        Assert.Equal(["report b.pdf", "report a.pdf", "report c.pdf"], await NamesAsync(repo, rootId, new(SearchSortOrder.NewestFirst)));
        Assert.Equal(["report c.pdf", "report b.pdf", "report a.pdf"], await NamesAsync(repo, rootId, new(SearchSortOrder.LargestFirst)));
    }

    [Fact]
    public async Task ModifiedWithin_FiltersByDate()
    {
        var (repo, rootId) = await SeedAsync();
        Assert.Equal(["report b.pdf"], await NamesAsync(repo, rootId, new(SearchSortOrder.Name, ModifiedWithin.Today)));
        Assert.Equal(["report a.pdf", "report b.pdf"], await NamesAsync(repo, rootId, new(SearchSortOrder.Name, ModifiedWithin.Week)));
        Assert.Equal(3, (await NamesAsync(repo, rootId, new(SearchSortOrder.Name, ModifiedWithin.Year))).Count);
    }

    [Fact]
    public async Task Extensions_FilterBothQueryPaths()
    {
        var (repo, rootId) = await SeedAsync();
        var index = new SQLiteIndexRepository(Path.Combine(_tempDir, "index.db"));
        await index.UpsertBatchAsync(
        [
            new FileIndexEntry
            {
                RootId = rootId, Name = "report d.dwg", FullPath = @"\\server\share\report d.dwg", ParentPath = @"\\server\share",
                Extension = ".dwg", Size = 1, ModifiedUtc = DateTime.UtcNow, CreatedUtc = DateTime.UtcNow, LastIndexedUtc = DateTime.UtcNow
            },
        ]);
        var dwgOnly = new SearchRefinement(Extensions: [".dwg"]);
        Assert.False(dwgOnly.IsDefault);
        Assert.Equal(["report d.dwg"], await NamesAsync(repo, rootId, dwgOnly));
        // Mid-word text goes through the LIKE fallback path
        Assert.Equal(["report d.dwg"], (await repo.SearchPageAsync("port", [rootId], 50, 0, SearchFileTypeFilter.All, null, null, null, dwgOnly))
            .Items.Select(r => r.Name).ToList());
    }

    [Fact]
    public async Task SizeRange_FiltersBothQueryPaths()
    {
        var (repo, rootId) = await SeedAsync();
        var over200 = new SearchRefinement(SearchSortOrder.Name) { MinSize = 200 };
        Assert.False(over200.IsDefault);
        Assert.Equal(["report b.pdf", "report c.pdf"], await NamesAsync(repo, rootId, over200));
        Assert.Equal(["report a.pdf", "report b.pdf"], await NamesAsync(repo, rootId, new SearchRefinement(SearchSortOrder.Name) { MaxSize = 300 }));
        Assert.Equal(["report b.pdf"], await NamesAsync(repo, rootId, new SearchRefinement(SearchSortOrder.Name) { MinSize = 200, MaxSize = 500 }));
        Assert.Equal(["report b.pdf", "report c.pdf"], (await repo.SearchPageAsync("port", [rootId], 50, 0, SearchFileTypeFilter.All, null, null, null, over200))
            .Items.Select(r => r.Name).Order().ToList());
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
