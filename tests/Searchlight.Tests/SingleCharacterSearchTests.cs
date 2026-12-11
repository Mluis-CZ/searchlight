using Searchlight.Core.Models;
using Searchlight.Core.Services;

namespace Searchlight.Tests;

/// <summary>One-letter queries read names starting with the letter off the NameLower index.</summary>
public sealed class SingleCharacterSearchTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "Searchlight_SingleChar_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_tempDir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task OneLetter_ExactNameFirst_ThenAlphabetical_PagesWithoutRepeats()
    {
        var share = Path.Combine(_tempDir, "share");
        Directory.CreateDirectory(share);
        foreach (var name in new[] { "beta a.txt", "Alpha.pdf", "a", "apple.txt", "Axle.dwg", "zebra.txt" })
        {
            await File.WriteAllTextAsync(Path.Combine(share, name), "x");
        }
        // Enough names starting with 'a' for the fast path; they sort after the ones above ("ax_" > "axle")
        for (var i = 0; i < SearchRepository.SingleCharacterFastPathMinNames; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(share, $"ay_{i:000}.txt"), "x");
        }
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
        var search = new SearchService(new SearchRepository(dbPath), rootService) { ResultLimit = 2 };

        var page1 = await search.SearchPageAsync("a", null, 0);
        var page2 = await search.SearchPageAsync("a", null, 2);

        Assert.Equal(["a", "Alpha.pdf"], page1.Items.Select(r => r.Name));
        Assert.True(page1.HasMore);
        Assert.Equal(["apple.txt", "Axle.dwg"], page2.Items.Select(r => r.Name));
        Assert.True(page2.HasMore);
        search.ResultLimit = 1000;
        var all = await search.SearchPageAsync("a", null, 0);
        Assert.Equal(4 + SearchRepository.SingleCharacterFastPathMinNames, all.Items.Count);
        Assert.DoesNotContain(all.Items, r => r.Name == "beta a.txt"); // only contains the letter

        // Few names start with 'z': the full ranked search runs (GoldenSnapshotTests covers its order)
        Assert.Equal(["zebra.txt"], (await search.SearchPageAsync("z", null, 0)).Items.Select(r => r.Name));
    }
}
