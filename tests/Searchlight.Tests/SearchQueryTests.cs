using Searchlight.Core.Models;
using Searchlight.Core.Search;
using Searchlight.Core.Services;

namespace Searchlight.Tests;

public sealed class SearchQueryTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "Searchlight_Query_" + Guid.NewGuid().ToString("N"));

    public SearchQueryTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); // pooled handles keep the db file
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void Parse_SplitsTextAndExtension()
    {
        var q = SearchQuery.Parse("ep6 ext:dwg");
        Assert.Equal("ep6", q.Text);
        Assert.Equal([".dwg"], q.Extensions);
        Assert.Empty(q.Locations);
    }

    [Fact]
    public void Parse_ExtensionList_NormalisesDotsAndCase() =>
        Assert.Equal([".dwg", ".pdf"], SearchQuery.Parse("ext:.DWG,pdf").Extensions);

    [Fact]
    public void Parse_QuotedLocation()
    {
        var q = SearchQuery.Parse("in:\"Team Photos\" hub");
        Assert.Equal(["Team Photos"], q.Locations);
        Assert.Equal("hub", q.Text);
    }

    [Fact]
    public void Parse_KeywordsAreCaseInsensitive() => Assert.Equal(["cad"], SearchQuery.Parse("IN:cad x").Locations);

    [Fact]
    public void Parse_EmptyFilter_IsIgnored()
    {
        var q = SearchQuery.Parse("ext:");
        Assert.Empty(q.Extensions);
        Assert.Equal(string.Empty, q.Text);
    }

    [Fact]
    public void Parse_PlainText_IsUnchanged() => Assert.Equal("battery pack", SearchQuery.Parse(" battery  pack ").Text);

    private static readonly SearchRoot[] Roots =
    [
        new() { Id = 1, Name = "Team Photos" },
        new() { Id = 2, Name = "CAD Drawings" },
        new() { Id = 3, Name = "CAD Old" },
        new() { Id = 4, Name = "Výkresy" },
    ];

    [Fact]
    public void ResolveLocations_NoFilter_IsNull() => Assert.Null(SearchQuery.ResolveLocations([], Roots));

    [Fact]
    public void ResolveLocations_UniquePrefix() => Assert.Equal([1L], SearchQuery.ResolveLocations(["team p"], Roots));

    [Fact]
    public void ResolveLocations_DiacriticsTolerant() => Assert.Equal([4L], SearchQuery.ResolveLocations(["vykresy"], Roots));

    [Fact]
    public void ResolveLocations_Unknown_IsEmpty() => Assert.Empty(SearchQuery.ResolveLocations(["nope"], Roots)!);

    [Fact]
    public void ResolveLocations_AmbiguousPrefix_IsEmpty() => Assert.Empty(SearchQuery.ResolveLocations(["CAD"], Roots)!);

    [Fact]
    public void ResolveLocations_ExactNameWinsOverPrefix()
    {
        SearchRoot[] roots = [new() { Id = 7, Name = "CAD" }, new() { Id = 8, Name = "CAD Old" }];
        Assert.Equal([7L], SearchQuery.ResolveLocations(["cad"], roots));
    }

    [Fact]
    public async Task Service_AppliesExtAndInFilters()
    {
        var db = Path.Combine(_tempDir, "index.db");
        var index = new SQLiteIndexRepository(db);
        await index.InitializeAsync();
        var roots = new SearchRootService(index);
        var a = await roots.AddRootAsync("Share A", @"\server\a");
        var b = await roots.AddRootAsync("Share B", @"\server\b");
        FileIndexEntry E(SearchRoot root, string name) => new()
        {
            RootId = root.Id, Name = name, FullPath = root.Path + "\\" + name, ParentPath = root.Path,
            Extension = Path.GetExtension(name), Size = 1, ModifiedUtc = DateTime.UtcNow, CreatedUtc = DateTime.UtcNow, LastIndexedUtc = DateTime.UtcNow
        };
        await index.UpsertBatchAsync([E(a, "report a.pdf"), E(a, "report d.dwg"), E(b, "report b.dwg")]);
        var service = new SearchService(new SearchRepository(db), roots);

        Names(await service.SearchPageAsync("report ext:dwg", null, 0)).Should(["report b.dwg", "report d.dwg"]);
        Names(await service.SearchPageAsync("report ext:dwg in:\"share a\"", null, 0)).Should(["report d.dwg"]);
        Assert.Empty((await service.SearchPageAsync("report in:Nope", null, 0)).Items);
        Assert.Equal("Nope", service.LastUnknownLocation);
        Assert.Equal(3, (await service.SearchPageAsync("report", null, 0)).Items.Count);
        Assert.Null(service.LastUnknownLocation);
    }

    private static List<string> Names(SearchPage page) => page.Items.Select(r => r.Name).OrderBy(n => n).ToList();
}

internal static class ListAssertExtensions
{
    public static void Should(this List<string> actual, string[] expected) => Assert.Equal(expected, actual);
}

public sealed class SearchQueryKeywordTests
{
    [Theory]
    [InlineData("pump ext:")]
    [InlineData("pump in:")]
    [InlineData("pump IN:\"\"")]
    public void DanglingKeyword_IsAFilter_NotText(string raw)
    {
        var q = SearchQuery.Parse(raw);
        Assert.Equal("pump", q.Text);
        Assert.True(q.HasKeywords);
    }

    [Fact]
    public void NoKeyword_HasKeywordsFalse() => Assert.False(SearchQuery.Parse("pump bracket").HasKeywords);
}

