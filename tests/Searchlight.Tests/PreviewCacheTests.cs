using Searchlight.Core.Preview;

namespace Searchlight.Tests;

public sealed class PreviewCacheTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"sl-cache-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static readonly DateTime Mtime = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    private static async Task<string> Store(PreviewCache cache, string key, int bytes)
    {
        var temp = cache.NewTempPath(key);
        await File.WriteAllBytesAsync(temp, new byte[bytes]);
        return cache.Commit(temp, key);
    }

    [Fact]
    public void Key_DependsOnPathSizeAndMtime_AndKeepsTheExtension()
    {
        var a = PreviewCache.KeyFor(@"\\server\cad\Part.DWG", 100, Mtime);
        Assert.EndsWith(".DWG", a);
        Assert.Equal(a, PreviewCache.KeyFor(@"\\SERVER\CAD\part.dwg".Replace("part.dwg", "Part.DWG"), 100, Mtime)); // path case doesn't matter
        Assert.NotEqual(a, PreviewCache.KeyFor(@"\\server\cad\Part.DWG", 101, Mtime));
        Assert.NotEqual(a, PreviewCache.KeyFor(@"\\server\cad\Part.DWG", 100, Mtime.AddSeconds(1)));
        Assert.NotEqual(a, PreviewCache.KeyFor(@"\\server\cad\Other.DWG", 100, Mtime));
        Assert.NotEqual(a, PreviewCache.KeyFor(@"\\server\cad\Part.DWG", 100, Mtime, variant: "first 2 MB"));
    }

    [Fact]
    public async Task Commit_ThenTryGet_ReturnsTheCachedFile()
    {
        var cache = new PreviewCache(_dir, 1_000_000);
        var key = PreviewCache.KeyFor(@"\\server\a.step", 10, Mtime);
        Assert.Null(cache.TryGet(key));

        var path = await Store(cache, key, 10);

        Assert.Equal(path, cache.TryGet(key));
        Assert.Equal(10, new FileInfo(path).Length);
    }

    [Fact]
    public async Task UnfinishedCopies_AreNeverReturned()
    {
        var cache = new PreviewCache(_dir, 1_000_000);
        var key = PreviewCache.KeyFor(@"\\server\a.step", 10, Mtime);
        await File.WriteAllBytesAsync(cache.NewTempPath(key), new byte[10]);
        Assert.Null(cache.TryGet(key));
    }

    [Fact]
    public async Task Trim_EvictsLeastRecentlyUsedUntilUnderTheCap()
    {
        var cache = new PreviewCache(_dir, 250);
        var old = await Store(cache, "old.dwg", 100);
        var mid = await Store(cache, "mid.dwg", 100);
        File.SetLastAccessTimeUtc(old, DateTime.UtcNow.AddHours(-2));
        File.SetLastAccessTimeUtc(mid, DateTime.UtcNow.AddHours(-1));
        Assert.NotNull(cache.TryGet("old.dwg")); // used again: now the most recent

        var newest = await Store(cache, "new.dwg", 100); // 300 > 250: one has to go

        Assert.True(File.Exists(old));
        Assert.False(File.Exists(mid));
        Assert.True(File.Exists(newest));
    }

    [Fact]
    public async Task Trim_NeverEvictsTheFileBeingShown()
    {
        var roomy = new PreviewCache(_dir, 1_000_000);
        var shown = await Store(roomy, "shown.step", 100);
        File.SetLastAccessTimeUtc(shown, DateTime.UtcNow.AddDays(-1));
        var other = await Store(roomy, "other.step", 100);

        new PreviewCache(_dir, 150).Trim(keep: shown);

        Assert.True(File.Exists(shown));
        Assert.False(File.Exists(other));
    }

    [Fact]
    public async Task Trim_RemovesStaleUnfinishedCopies()
    {
        var cache = new PreviewCache(_dir, 1_000_000);
        var temp = cache.NewTempPath("x.dwg");
        await File.WriteAllBytesAsync(temp, new byte[5]);
        File.SetLastWriteTimeUtc(temp, DateTime.UtcNow.AddHours(-3));

        cache.Trim();

        Assert.False(File.Exists(temp));
    }

    [Fact]
    public async Task Commit_ReplacesAnOlderCopyOfTheSameKey()
    {
        var cache = new PreviewCache(_dir, 1_000_000);
        await Store(cache, "k.dwg", 5);
        var path = await Store(cache, "k.dwg", 7);
        Assert.Equal(7, new FileInfo(path).Length);
    }
}
