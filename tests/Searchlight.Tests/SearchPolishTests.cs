using Searchlight.Core.Models;
using Searchlight.Core.Preview;
using Searchlight.Core.Search;

namespace Searchlight.Tests;

/// <summary>Typed size:/modified: filters, their chips, and the matched-letter highlight.</summary>
public sealed class SearchPolishTests
{
    [Theory]
    [InlineData(">10MB", 10L << 20, null)]
    [InlineData("10mb", 10L << 20, null)]
    [InlineData("<500KB", null, 500L << 10)]
    [InlineData("<=1.5gb", null, 1610612736L)]
    [InlineData("1MB-20MB", 1L << 20, 20L << 20)]
    [InlineData("20MB-1MB", 1L << 20, 20L << 20)]
    [InlineData("2,5M", 2621440L, null)]
    public void SizeRange_Parses(string value, long? min, long? max)
    {
        Assert.True(SearchQuery.TryParseSizeRange(value, out var a, out var b));
        Assert.Equal(min, a);
        Assert.Equal(max, b);
    }

    [Theory]
    [InlineData("")]
    [InlineData("big")]
    [InlineData(">")]
    [InlineData("1MB-x")]
    public void SizeRange_RejectsJunk(string value) => Assert.False(SearchQuery.TryParseSizeRange(value, out _, out _));

    [Fact]
    public void Parse_TakesSizeAndModified_OutOfTheText()
    {
        var q = SearchQuery.Parse("pump size:>10MB modified:week ext:dwg");
        Assert.Equal("pump", q.Text);
        Assert.Equal(10L << 20, q.MinSize);
        Assert.Null(q.MaxSize);
        Assert.Equal(ModifiedWithin.Week, q.Modified);
        Assert.True(q.HasKeywords);
        Assert.True(q.HasFilters);
    }

    [Fact]
    public void Parse_KeywordWithoutValue_IsNotSearchedAsText()
    {
        var q = SearchQuery.Parse("pump size:");
        Assert.Equal("pump", q.Text);
        Assert.True(q.HasKeywords);
        Assert.Null(q.MinSize);
    }

    [Fact]
    public void FilterTokens_GiveOneChipPerCompleteFilter()
    {
        var chips = SearchQuery.FilterTokens("pump ext:dwg size:1MB-5MB modified:today in:\"Team Photos\" size:");
        Assert.Equal(["ext:dwg", "size:1MB-5MB", "modified:today", "in:\"Team Photos\""], chips.Select(c => c.Token));
        Assert.Equal("Type: dwg", chips[0].Label);
        Assert.Equal("Size: 1 MB – 5 MB", chips[1].Label);
        Assert.Equal("In: Team Photos", chips[3].Label);
    }

    [Fact]
    public void RemoveToken_DropsTheFilter_AndKeepsTextWords()
    {
        Assert.Equal("pump modified:week", SearchQuery.RemoveToken("pump size:>10MB modified:week", "size:>10MB"));
        Assert.Equal("invoice pump", SearchQuery.RemoveToken("text:invoice pump", "text:invoice"));
        Assert.Equal("pump", SearchQuery.RemoveToken("pump", "ext:pdf"));
    }

    [Fact]
    public void Highlight_MarksEachWord_PreferringWordStarts()
    {
        Assert.Equal([(6, 4)], NameHighlighter.Ranges("Hydro_Pump.dwg", "pump"));
        Assert.Equal([(0, 4), (5, 3)], NameHighlighter.Ranges("pump frame.dwg", "fra pump"));
        // Accent-insensitive, filters ignored
        Assert.Equal([(0, 6)], NameHighlighter.Ranges("Výkres 12.pdf", "vykres ext:pdf"));
        Assert.Empty(NameHighlighter.Ranges("pump.dwg", "ext:dwg"));
        Assert.Empty(NameHighlighter.Ranges("pump.dwg", "valve"));
    }

    [Theory]
    [InlineData(".jpg", 5_000_000L, false, PeekKind.Image)]
    [InlineData(".HEIC", 5_000_000L, false, PeekKind.Image)]
    [InlineData(".png", 90_000_000L, false, PeekKind.None)]   // too big for a quick look
    [InlineData(".pdf", 2_000_000L, false, PeekKind.Pdf)]
    [InlineData(".stl", 2_000_000L, false, PeekKind.Model)]
    [InlineData(".glb", 30_000_000L, false, PeekKind.None)]
    [InlineData(".dwg", 2_000_000L, false, PeekKind.None)]
    [InlineData(".svg", 50_000L, false, PeekKind.Svg)]
    [InlineData(".MP4", 900_000_000L, false, PeekKind.Video)] // Windows makes the frame: size doesn't matter
    [InlineData(".obj", 2_000_000L, false, PeekKind.Model)]
    [InlineData(".jpg", 0L, false, PeekKind.None)]
    [InlineData(".jpg", 10L, true, PeekKind.None)]
    public void PeekKind_FromExtensionAndSize(string ext, long size, bool isDir, PeekKind expected)
        => Assert.Equal(expected, PeekSupport.KindOf(ext, size, isDir));

    [Theory]
    [InlineData(1000, 5)]   // launcher
    [InlineData(700, 4)]    // launcher with a side panel
    [InlineData(560, 3)]    // drawer
    [InlineData(300, 2)]
    [InlineData(150, 1)]
    public void GalleryTiles_FillTheRow(double width, int columns)
    {
        var (cols, itemWidth, itemHeight) = GalleryLayout.TileSize(width);
        Assert.Equal(columns, cols);
        Assert.True(cols * itemWidth <= width, "tiles must fit on one row");
        Assert.True(itemWidth - GalleryLayout.Gap >= GalleryLayout.MinWidth || cols == 1);
        Assert.True(itemHeight > itemWidth * 0.7);
    }

    [Fact]
    public void SetFilter_AddsReplacesAndRemoves_KeepingTheWords()
    {
        Assert.Equal("pump ext:pdf", SearchQuery.SetFilter("pump", "ext:", "pdf"));
        Assert.Equal("pump size:>1MB ext:dwg,dxf", SearchQuery.SetFilter("pump ext:pdf size:>1MB", "ext:", "dwg,dxf"));
        Assert.Equal("pump", SearchQuery.SetFilter("pump modified:week", "modified:", null));
        Assert.Equal("in:\"Team Photos\"", SearchQuery.SetFilter("", "in:", "Team Photos"));
        Assert.Equal("Team Photos", SearchQuery.FilterValue("x in:\"Team Photos\"", "in:"));
        Assert.Null(SearchQuery.FilterValue("x", "size:"));
    }
}
