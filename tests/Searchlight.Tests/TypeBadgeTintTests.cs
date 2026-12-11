using Searchlight.Core.Models;
using Xunit;

namespace Searchlight.Tests;

public sealed class TypeBadgeTintTests
{
    [Theory]
    [InlineData(".pdf", false, "#2EF44336", "#66F44336")]
    [InlineData(".dwg", false, "#2E29B6F6", "#6629B6F6")]
    [InlineData("", true, "#2EFFCA28", "#66FFCA28")]
    [InlineData(".zzz", false, "#2E60CDFF", "#6660CDFF")]
    public void Tint_UsesTypeColour_WithFixedAlpha(string ext, bool isDir, string fill, string stroke)
    {
        var r = new SearchResult { Extension = ext, IsDirectory = isDir };
        Assert.Equal(fill, r.TypeBadgeFillHex);
        Assert.Equal(stroke, r.TypeBadgeStrokeHex);
    }
}
