using Searchlight.Core.Search;

namespace Searchlight.Tests;

public sealed class AutocompleteEngineTests
{
    private static readonly string[] NoHistory = [];
    private static readonly string[] Exts = ["pdf", "dwg", "dxf"];
    private static readonly string[] Locs = ["Team Photos", "CAD Drawings"];

    private static AutocompleteSuggestion? S(string text, string[]? history = null) =>
        AutocompleteEngine.Suggest(text, history ?? NoHistory, Exts, Locs);

    [Fact]
    public void History_CompletesWholeQuery_CaseInsensitive()
    {
        var s = S("EP", ["ep6 bracket"]);
        Assert.NotNull(s);
        Assert.Equal("ep6 bracket", s!.Accepted);
        Assert.Equal("6 bracket", s.GhostSuffix);
        Assert.Equal(AutocompleteSource.History, s.Source);
    }

    [Fact]
    public void History_BeatsKeyword() =>
        Assert.Equal(AutocompleteSource.History, S("e", ["ext report"])!.Source);

    [Fact]
    public void TrailingSpace_NoSuggestion() => Assert.Null(S("ep6 "));

    [Fact]
    public void EqualToHistoryEntry_NoSuggestion() => Assert.Null(S("ep6 bracket", ["ep6 bracket"]));

    [Fact]
    public void EmptyText_NoSuggestion() => Assert.Null(S("", ["ep6"]));

    [Theory]
    [InlineData("pump e", "pump ext:", "xt:")]
    [InlineData("ex", "ext:", "t:")]
    [InlineData("ext", "ext:", ":")]
    [InlineData("in", "in:", ":")]
    [InlineData("IN", "IN:", ":")]
    public void Keywords(string text, string accepted, string ghost)
    {
        var s = S(text);
        Assert.Equal(accepted, s!.Accepted);
        Assert.Equal(ghost, s.GhostSuffix);
        Assert.Equal(AutocompleteSource.Keyword, s.Source);
    }

    [Fact]
    public void Extension_MostCommonStartingWithPartial()
    {
        var s = S("ext:d");
        Assert.Equal("ext:dwg", s!.Accepted);
        Assert.Equal("wg", s.GhostSuffix);
        Assert.Equal(AutocompleteSource.Extension, s.Source);
    }

    [Fact]
    public void Extension_Empty_MostCommon() => Assert.Equal("ext:pdf", S("ext:")!.Accepted);

    [Fact]
    public void Extension_DotTolerated() => Assert.Equal("ext:.dwg", S("ext:.d")!.Accepted);

    [Fact]
    public void Extension_Complete_NoSuggestion() => Assert.Null(S("ext:dwg"));

    [Fact]
    public void Location_WithSpaces_IsQuoted()
    {
        var s = S("in:te");
        Assert.Equal("in:\"Team Photos\"", s!.Accepted);
        Assert.Equal("am Photos", s.GhostSuffix);
        Assert.Equal(AutocompleteSource.Location, s.Source);
        // the parser reads the accepted text back to that root
        Assert.Equal(["Team Photos"], SearchQuery.Parse(s.Accepted).Locations);
    }

    [Fact]
    public void Location_AlreadyQuoted_Continues()
    {
        var s = S("pump in:\"cad d");
        Assert.Equal("pump in:\"CAD Drawings\"", s!.Accepted);
        Assert.Equal("rawings\"", s.GhostSuffix);
    }

    [Fact]
    public void Location_Diacritics()
    {
        var s = AutocompleteEngine.Suggest("in:vyk", NoHistory, Exts, ["Výkresy"]);
        Assert.Equal("in:Výkresy", s!.Accepted);
        Assert.Equal("resy", s.GhostSuffix);
    }

    [Theory]
    [InlineData("pump bat", "bat")]
    [InlineData("bat", "bat")]
    [InlineData("a", null)]
    [InlineData("pump ", null)]
    [InlineData("ext:d", null)]
    [InlineData("in:te", null)]
    [InlineData("in", null)]
    [InlineData("ext", null)]
    [InlineData("pump \"bat", null)]
    public void NamePrefix(string text, string? expected) => Assert.Equal(expected, AutocompleteEngine.NamePrefix(text));

    [Fact]
    public void FromName_ReplacesLastWord_KeepsRealName()
    {
        var s = AutocompleteEngine.FromName("pump zlut", "Žlutý.pdf");
        Assert.Equal("pump Žlutý.pdf", s!.Accepted);
        Assert.Equal("ý.pdf", s.GhostSuffix);
        Assert.Equal(AutocompleteSource.Name, s.Source);
    }

    [Fact]
    public void FromName_NotAPrefix_Null() => Assert.Null(AutocompleteEngine.FromName("pump zz", "Žlutý.pdf"));

    [Fact]
    public void FromName_Equal_Null() => Assert.Null(AutocompleteEngine.FromName("pump zluty.pdf", "Žlutý.pdf"));
}
