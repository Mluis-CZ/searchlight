using Searchlight.Core.Models;
using Searchlight.Core.Search;
using Searchlight.Core.Services;

namespace Searchlight.Tests;

/// <summary>changed: (newest first) and dupes: (same name and size) browse views.</summary>
public sealed class BrowseViewTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "Searchlight_Browse_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_tempDir, recursive: true); } catch (IOException) { }
    }

    [Theory]
    [InlineData("changed:", SearchView.RecentlyChanged, "")]
    [InlineData("changed: pump", SearchView.RecentlyChanged, "pump")]
    [InlineData("dupes:report", SearchView.Duplicates, "report")]
    [InlineData("DUPES: ext:pdf", SearchView.Duplicates, "")]
    [InlineData("report", SearchView.Normal, "report")]
    public void Keywords_SelectTheView(string raw, SearchView view, string text)
    {
        var q = SearchQuery.Parse(raw);
        Assert.Equal(view, q.View);
        Assert.Equal(text, q.Text);
    }

    [Fact]
    public async Task RecentlyChanged_NewestFirst_FilesOnly_NarrowedByName_FutureDatesLeftOut()
    {
        var (search, share) = await SetUpAsync(async share =>
        {
            Write(share, "old.txt", 1, DateTime.UtcNow.AddDays(-30));
            Write(share, "newest pump.txt", 1, DateTime.UtcNow.AddHours(-1));
            Write(share, "middle pump.txt", 1, DateTime.UtcNow.AddDays(-2));
            Write(share, "wrong clock.txt", 1, DateTime.UtcNow.AddYears(3));
            Directory.CreateDirectory(Path.Combine(share, "a folder"));
            await Task.CompletedTask;
        });

        var all = await search.SearchPageAsync("changed:", null, 0);
        Assert.Equal(["newest pump.txt", "middle pump.txt", "old.txt"], all.Items.Select(r => r.Name));

        var pumps = await search.SearchPageAsync("changed: pump", null, 0);
        Assert.Equal(["newest pump.txt", "middle pump.txt"], pumps.Items.Select(r => r.Name));
    }

    [Fact]
    public async Task FiltersOnly_ListNewestMatches_AndBareKeywordListsNothing()
    {
        var (search, _) = await SetUpAsync(async share =>
        {
            Write(share, "small.glb", 10, DateTime.UtcNow.AddDays(-3));
            Write(share, "big.glb", 5000, DateTime.UtcNow.AddDays(-1));
            Write(share, "big.txt", 5000, DateTime.UtcNow.AddHours(-1));
            await Task.CompletedTask;
        });

        Assert.Equal(["big.glb", "small.glb"], (await search.SearchPageAsync("ext:glb", null, 0)).Items.Select(r => r.Name));
        Assert.Equal(["big.txt", "big.glb"], (await search.SearchPageAsync("size:>1KB", null, 0)).Items.Select(r => r.Name));
        Assert.Equal(["big.glb"], (await search.SearchPageAsync("ext:glb size:>1KB", null, 0)).Items.Select(r => r.Name));
        Assert.Empty((await search.SearchPageAsync("size:", null, 0)).Items);
    }

    [Fact]
    public async Task Duplicates_SameNameAndSize_BiggestWasteFirst_CopiesTogether_Paged()
    {
        var (search, _) = await SetUpAsync(async share =>
        {
            foreach (var dir in new[] { "a", "b", "c" })
            {
                Directory.CreateDirectory(Path.Combine(share, dir));
            }
            Write(share, @"a\Drawing.pdf", 5000);
            Write(share, @"b\drawing.PDF", 5000);   // same name ignoring case, same size
            Write(share, @"a\small.txt", 10);
            Write(share, @"b\small.txt", 10);
            Write(share, @"c\small.txt", 10);
            Write(share, @"c\Drawing.pdf", 4999);   // different size: not a copy
            Write(share, @"a\unique.txt", 10);
            Write(share, @"a\empty.txt", 0);
            Write(share, @"b\empty.txt", 0);        // empty files are not reported
            await Task.CompletedTask;
        });

        var page = await search.SearchPageAsync("dupes:", null, 0);

        Assert.Equal(["Drawing.pdf", "drawing.PDF", "small.txt", "small.txt", "small.txt"],
            page.Items.Select(r => r.Name).Take(2).OrderBy(n => n, StringComparer.Ordinal).Concat(page.Items.Skip(2).Select(r => r.Name)));
        Assert.All(page.Items.Take(2), r => Assert.Equal(2, r.DuplicateCount));
        Assert.All(page.Items.Skip(2), r => Assert.Equal(3, r.DuplicateCount));
        Assert.True(page.Items[0].IsDuplicate);

        search.ResultLimit = 3;
        var p1 = await search.SearchPageAsync("dupes:", null, 0);
        var p2 = await search.SearchPageAsync("dupes:", null, 3);
        Assert.True(p1.HasMore);
        Assert.False(p2.HasMore);
        Assert.Equal(5, p1.Items.Concat(p2.Items).Select(r => r.Id).Distinct().Count());

        Assert.Equal(3, (await search.SearchPageAsync("dupes: small", null, 0)).Items.Count);
    }

    private async Task<(SearchService Search, string Share)> SetUpAsync(Func<string, Task> seed)
    {
        var share = Path.Combine(_tempDir, "share");
        Directory.CreateDirectory(share);
        await seed(share);
        var dbPath = Path.Combine(_tempDir, "index.db");
        var repo = new SQLiteIndexRepository(dbPath);
        await repo.InitializeAsync();
        foreach (var seeded in await repo.GetRootsAsync())
        {
            await repo.SetRootEnabledAsync(seeded.Id, false);
        }
        var root = await repo.InsertRootAsync(new SearchRoot { Name = "Share", Path = share });
        var rootService = new SearchRootService(repo);
        using (var coordinator = new IndexingCoordinator(repo, rootService, new FileScanner()))
        {
            await coordinator.StartInitialScanAsync(root.Id);
        }
        return (new SearchService(new SearchRepository(dbPath), rootService), share);
    }

    private static void Write(string share, string relative, int size, DateTime? modifiedUtc = null)
    {
        var path = Path.Combine(share, relative);
        File.WriteAllBytes(path, new byte[size]);
        if (modifiedUtc is { } m)
        {
            File.SetLastWriteTimeUtc(path, m);
        }
    }
}
