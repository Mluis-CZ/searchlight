using Searchlight.Core.Models;
using Searchlight.Core.Services;

namespace Searchlight.Tests;

public sealed class AutocompleteIndexTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "Searchlight_AC_" + Guid.NewGuid().ToString("N"));

    public AutocompleteIndexTests() => Directory.CreateDirectory(_tempDir);

    private async Task<(SearchService Service, SearchRootService Roots, long A, long B)> SeedAsync()
    {
        var db = Path.Combine(_tempDir, "index.db");
        var index = new SQLiteIndexRepository(db);
        await index.InitializeAsync();
        var roots = new SearchRootService(index);
        var a = await roots.AddRootAsync("Share A", @"\server\a");
        var b = await roots.AddRootAsync("Share B", @"\server\b");
        var now = DateTime.UtcNow;
        FileIndexEntry E(SearchRoot root, string name, double daysAgo, bool dir = false) => new()
        {
            RootId = root.Id,
            Name = name,
            FullPath = root.Path + @"\" + name,
            ParentPath = root.Path,
            Extension = dir ? string.Empty : Path.GetExtension(name),
            IsDirectory = dir,
            Size = 1,
            ModifiedUtc = now.AddDays(-daysAgo),
            CreatedUtc = now.AddDays(-daysAgo),
            LastIndexedUtc = now
        };
        await index.UpsertBatchAsync(
        [
            E(a, "Battery pack.step", 1),
            E(a, "battery.dwg", 2),
            E(a, "batterz.dwg", 1),       // same length as battery.dwg, newer → wins the tie
            E(a, "Žlutý kůň.pdf", 3),
            E(a, "docs.dwg", 3, dir: true), // a folder named like a file: not counted as an extension
            E(b, "bathroom.dwg", 1),
            E(b, "bat.pdf", 1),
        ]);
        return (new SearchService(new SearchRepository(db), roots), roots, a.Id, b.Id);
    }

    [Fact]
    public async Task SuggestName_ShortestThenNewest()
    {
        var (service, _, a, _) = await SeedAsync();
        Assert.Equal("batterz.dwg", await service.SuggestNameAsync("batt", a));
        Assert.Equal("bat.pdf", await service.SuggestNameAsync("bat", null));
    }

    [Fact]
    public async Task SuggestName_DiacriticsInsensitive()
    {
        var (service, _, _, _) = await SeedAsync();
        Assert.Equal("Žlutý kůň.pdf", await service.SuggestNameAsync("zlut", null));
        Assert.Equal("Žlutý kůň.pdf", await service.SuggestNameAsync("ŽLU", null));
    }

    [Fact]
    public async Task SuggestName_RespectsScopeAndDisabledRoots()
    {
        var (service, roots, a, b) = await SeedAsync();
        Assert.Equal("bathroom.dwg", await service.SuggestNameAsync("bath", b));
        Assert.Null(await service.SuggestNameAsync("bath", a));
        await roots.SetRootEnabledAsync(b, false);
        Assert.Null(await service.SuggestNameAsync("bath", null));
    }

    [Fact]
    public async Task SuggestName_FiltersByExtension()
    {
        var (service, _, a, b) = await SeedAsync();
        Assert.Equal("batterz.dwg", await service.SuggestNameAsync("bat", null, [".dwg"]));
        Assert.Equal("bathroom.dwg", await service.SuggestNameAsync("bat", [b], [".dwg"]));
        Assert.Null(await service.SuggestNameAsync("bat", [a, b], [".zip"]));
    }

    [Fact]
    public async Task SuggestName_NoMatch_Null()
    {
        var (service, _, _, _) = await SeedAsync();
        Assert.Null(await service.SuggestNameAsync("qqq", null));
    }

    [Fact]
    public async Task KnownExtensions_MostCommonFirst_FilesOnly()
    {
        var (service, _, _, _) = await SeedAsync();
        var exts = await service.GetKnownExtensionsAsync();
        Assert.Equal(["dwg", "pdf", "step"], exts);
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
