using System.Text;
using Searchlight.Core.Preview;

namespace Searchlight.Tests;

public sealed class DxfSvgConverterTests
{
    private static string Dxf(params string[] groups) => string.Join("\n", groups) + "\n";

    private static string Convert(string dxf) => DxfSvgConverter.Convert(new MemoryStream(Encoding.ASCII.GetBytes(dxf)));

    [Fact]
    public void Lines_ArcsAndBlocks_BecomeOnePath()
    {
        var dxf = Dxf(
            "0", "SECTION", "2", "BLOCKS",
            "0", "BLOCK", "2", "BOX", "10", "0", "20", "0",
            "0", "LINE", "10", "0", "20", "0", "11", "1", "21", "0",
            "0", "ENDBLK",
            "0", "ENDSEC",
            "0", "SECTION", "2", "ENTITIES",
            "0", "LINE", "8", "0", "10", "0", "20", "0", "11", "100", "21", "50",
            "0", "CIRCLE", "10", "50", "20", "25", "40", "10",
            "0", "INSERT", "2", "BOX", "10", "10", "20", "10", "41", "5", "42", "5",
            "0", "ENDSEC", "0", "EOF");
        var svg = Convert(dxf);
        Assert.StartsWith("<svg", svg);
        Assert.Contains("<path", svg);
        // the circle is drawn as many short segments; the line and the block's line are there too
        Assert.True(svg.Split('L').Length > 40);
    }

    [Fact]
    public void PaperSpaceOnly_IsReportedAsEmpty()
    {
        var dxf = Dxf("0", "SECTION", "2", "ENTITIES",
            "0", "LINE", "67", "1", "10", "0", "20", "0", "11", "1", "21", "1",
            "0", "ENDSEC", "0", "EOF");
        Assert.Throws<MeshNotSupportedException>(() => Convert(dxf));
    }

    [Fact]
    public void SelfReferencingBlocks_StopAtTheDepthLimit()
    {
        var dxf = Dxf(
            "0", "SECTION", "2", "BLOCKS",
            "0", "BLOCK", "2", "A", "10", "0", "20", "0",
            "0", "LINE", "10", "0", "20", "0", "11", "1", "21", "1",
            "0", "INSERT", "2", "A", "10", "1", "20", "0",
            "0", "ENDBLK", "0", "ENDSEC",
            "0", "SECTION", "2", "ENTITIES",
            "0", "INSERT", "2", "A", "10", "0", "20", "0",
            "0", "ENDSEC", "0", "EOF");
        Assert.Contains("<path", Convert(dxf));
    }

    [Fact]
    public void BinaryDxf_GoesToTheFullPreview()
    {
        var bytes = Encoding.ASCII.GetBytes("AutoCAD Binary DXF\r\n\u001a\0rest");
        Assert.Throws<MeshNotSupportedException>(() => DxfSvgConverter.Convert(new MemoryStream(bytes)));
    }

    [Fact]
    public void Dxf_IsAPeekKind()
    {
        Assert.Equal(PeekKind.Dxf, PeekSupport.KindOf(".DXF", 1_000_000, false));
        Assert.Equal(PeekKind.None, PeekSupport.KindOf(".dxf", 40L * 1024 * 1024, false));
    }
}
