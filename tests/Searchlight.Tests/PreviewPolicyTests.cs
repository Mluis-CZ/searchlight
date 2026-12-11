using Searchlight.Core.Preview;

namespace Searchlight.Tests;

public sealed class PreviewPolicyTests
{
    [Theory]
    [InlineData(".STP", PreviewKind.Model3D)]
    [InlineData(".Dwg", PreviewKind.Cad2D)]
    [InlineData(".pdf", PreviewKind.Pdf)]
    [InlineData(".sldprt", PreviewKind.None)]
    [InlineData("", PreviewKind.None)]
    [InlineData(null, PreviewKind.None)]
    [InlineData(".gz", PreviewKind.None)]
    [InlineData(".JPG", PreviewKind.Image)]
    [InlineData(".mp4", PreviewKind.Video)]
    [InlineData(".wav", PreviewKind.Audio)]
    [InlineData(".log", PreviewKind.Text)]
    [InlineData("stl", PreviewKind.Model3D)]
    [InlineData(".docx", PreviewKind.Office)]
    [InlineData(".DOC", PreviewKind.Office)]
    [InlineData(".xlsx", PreviewKind.Office)]
    [InlineData(".xls", PreviewKind.Office)]
    [InlineData(".xlsm", PreviewKind.Office)]
    [InlineData(".pptx", PreviewKind.Office)]
    [InlineData(".ppt", PreviewKind.Office)]
    [InlineData(".msg", PreviewKind.Office)]
    [InlineData(".rtf", PreviewKind.Office)]
    public void KindFor_MapsCaseInsensitively(string? ext, PreviewKind expected) =>
        Assert.Equal(expected, PreviewPolicy.KindFor(ext, false));

    [Fact]
    public void Directory_IsNone() => Assert.Equal(PreviewKind.None, PreviewPolicy.KindFor(".stl", true));

    [Fact]
    public void LargeStep_NeedsConfirmation()
    {
        Assert.True(PreviewPolicy.NeedsLoadConfirmation(PreviewKind.Model3D, ".step", 51L << 20));
        Assert.False(PreviewPolicy.NeedsLoadConfirmation(PreviewKind.Model3D, ".step", 49L << 20));
        Assert.True(PreviewPolicy.NeedsLoadConfirmation(PreviewKind.Model3D, ".IGS", 51L << 20));
    }

    [Fact]
    public void LargeStl_UsesCadLimit()
    {
        Assert.False(PreviewPolicy.NeedsLoadConfirmation(PreviewKind.Model3D, ".stl", 100L << 20));
        Assert.True(PreviewPolicy.NeedsLoadConfirmation(PreviewKind.Cad2D, ".dwg", 151L << 20));
    }

    [Fact]
    public void UnknownSize_NoConfirmation() =>
        Assert.False(PreviewPolicy.NeedsLoadConfirmation(PreviewKind.Cad2D, ".dwg", null));

    [Fact]
    public void Text_NeverConfirms() =>
        Assert.False(PreviewPolicy.NeedsLoadConfirmation(PreviewKind.Text, ".log", 900L << 20));

    [Theory]
    [InlineData(".docx", "docx")]
    [InlineData(".DOCM", "docx")]
    [InlineData(".xlsx", "sheet")]
    [InlineData(".xls", "sheet")]
    [InlineData(".xlsm", "sheet")]
    [InlineData(".xlsb", "sheet")]
    [InlineData(".doc", null)]
    [InlineData(".pptx", null)]
    [InlineData(".msg", null)]
    [InlineData(null, null)]
    public void OfficeWebFallback_OnlyForFormatsTheViewerCanConvert(string? ext, string? expected) =>
        Assert.Equal(expected, PreviewPolicy.OfficeWebFallback(ext));

    [Theory]
    [InlineData(".x_t", true)]
    [InlineData(".X_B", true)]
    [InlineData(".xmt_txt", true)]
    [InlineData(".step", false)]
    [InlineData(null, false)]
    public void Parasolid_IsRecognised(string? ext, bool expected) =>
        Assert.Equal(expected, PreviewPolicy.IsParasolid(ext));
}
