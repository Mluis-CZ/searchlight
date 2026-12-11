using Searchlight.Core.Search;

namespace Searchlight.Tests;

public class TextFoldTests
{
    [Fact]
    public void Fold_LowercasesAndRemovesDiacritics() => Assert.Equal("zluty kun", TextFold.Fold("Žlutý KŮŇ"));

    [Fact]
    public void Fold_KeepsTheLength() => Assert.Equal("Příliš".Length, TextFold.Fold("Příliš").Length);

    [Theory]
    [InlineData("Žlutý.pdf", "ZLUT", true)]
    [InlineData("Žlutý.pdf", "žlutý", true)]
    [InlineData("abc", "abcd", false)]
    [InlineData("abc", "", true)]
    public void StartsWithFolded(string text, string prefix, bool expected) =>
        Assert.Equal(expected, TextFold.StartsWithFolded(text, prefix));

    [Fact]
    public void Surrogates_DoNotThrow()
    {
        Assert.Equal("x📷", TextFold.Fold("X📷"));
        Assert.True(TextFold.StartsWithFolded("📷 photos", "📷"));
        Assert.False(TextFold.StartsWithFolded("📷 photos", "a"));
        Assert.NotNull(AutocompleteEngine.Suggest("x📷", ["x📷 more"], [], []));
        Assert.Null(AutocompleteEngine.Suggest("a", ["📷 photos"], [], []));
    }
}
