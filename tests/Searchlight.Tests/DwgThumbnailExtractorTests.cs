using Searchlight.Core.Preview;

namespace Searchlight.Tests;

public class DwgThumbnailExtractorTests
{
    private static readonly byte[] Sentinel =
        [0x1F, 0x25, 0x6D, 0x07, 0xD4, 0x36, 0x28, 0x28, 0x9D, 0x57, 0xCA, 0x3F, 0x9D, 0x44, 0x10, 0x2B];

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];

    /// <summary>8-bit DIB, 2x2, 256-colour palette, 4-byte rows: what AutoCAD 2000-2013 writes.</summary>
    private static byte[] Dib8()
    {
        var header = new byte[40];
        BitConverter.GetBytes(40).CopyTo(header, 0);   // biSize
        BitConverter.GetBytes(2).CopyTo(header, 4);    // width
        BitConverter.GetBytes(2).CopyTo(header, 8);    // height
        BitConverter.GetBytes((short)1).CopyTo(header, 12);
        BitConverter.GetBytes((short)8).CopyTo(header, 14); // bit count
        return [.. header, .. new byte[256 * 4], .. new byte[8]];
    }

    /// <summary>A DWG-like file: version, preview address at 0x0D, then the preview section.</summary>
    private static byte[] Dwg(params (byte Code, byte[] Data)[] images) => DwgAt(0x40, staleAddress: false, images);

    private static byte[] DwgAt(int sectionAt, bool staleAddress, params (byte Code, byte[] Data)[] images)
    {
        var file = new List<byte>(System.Text.Encoding.ASCII.GetBytes("AC1015"));
        while (file.Count < sectionAt) file.Add(0);
        var address = staleAddress ? 0x7FFF0 : sectionAt;
        BitConverter.GetBytes(address).CopyTo(CollectionsMarshalSpan(file)[0x0D..]);

        file.AddRange(Sentinel);
        file.AddRange(BitConverter.GetBytes(0)); // overall size (not relied on)
        file.Add((byte)(images.Length + 1));
        var payloadStart = file.Count + (images.Length + 1) * 9;
        var header = new byte[80];
        var entries = new List<(byte, int, int)> { (1, payloadStart, header.Length) };
        var at = payloadStart + header.Length;
        foreach (var (code, data) in images)
        {
            entries.Add((code, at, data.Length));
            at += data.Length;
        }
        foreach (var (code, start, size) in entries)
        {
            file.Add(code);
            file.AddRange(BitConverter.GetBytes(start));
            file.AddRange(BitConverter.GetBytes(size));
        }
        file.AddRange(header);
        foreach (var (_, data) in images) file.AddRange(data);
        file.AddRange(new byte[64]); // rest of the drawing
        return [.. file];
    }

    private static Span<byte> CollectionsMarshalSpan(List<byte> list) => System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list);

    [Fact]
    public void Png_IsReturnedAsIs()
    {
        var result = DwgThumbnailExtractor.Extract(new MemoryStream(Dwg((6, Png))));
        Assert.Equal(Png, result);
    }

    [Fact]
    public void Png_IsPreferredOverBmp()
    {
        var result = DwgThumbnailExtractor.Extract(new MemoryStream(Dwg((2, Dib8()), (6, Png))));
        Assert.Equal(Png, result);
    }

    [Fact]
    public void Dib_GetsABitmapFileHeader_WithPixelOffsetAfterThePalette()
    {
        var dib = Dib8();
        var result = DwgThumbnailExtractor.Extract(new MemoryStream(Dwg((2, dib))))!;

        Assert.Equal((byte)'B', result[0]);
        Assert.Equal((byte)'M', result[1]);
        Assert.Equal(14 + dib.Length, BitConverter.ToInt32(result, 2));
        Assert.Equal(14 + 40 + 256 * 4, BitConverter.ToInt32(result, 10));
        Assert.Equal(dib, result[14..]);
    }

    [Fact]
    public void StaleAddress_FallsBackToSentinelScan()
    {
        var result = DwgThumbnailExtractor.Extract(new MemoryStream(DwgAt(0x80, staleAddress: true, (6, Png))));
        Assert.Equal(Png, result);
    }

    [Fact]
    public void OnlyWmf_ReturnsNull()
    {
        Assert.Null(DwgThumbnailExtractor.Extract(new MemoryStream(Dwg((3, new byte[32])))));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(200)]
    public void NotADrawing_ReturnsNull(int length)
    {
        var bytes = new byte[length];
        new Random(length).NextBytes(bytes);
        Assert.Null(DwgThumbnailExtractor.Extract(new MemoryStream(bytes)));
    }

    [Fact]
    public void TruncatedPayload_ReturnsNull()
    {
        var file = Dwg((6, Png));
        Assert.Null(DwgThumbnailExtractor.Extract(new MemoryStream(file[..(file.Length - 64 - Png.Length + 3)])));
    }

    [Fact]
    public async Task ExtractAsync_ReadsAFileOnDisk()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sl-dwg-{Guid.NewGuid():N}.dwg");
        await File.WriteAllBytesAsync(path, Dwg((6, Png)));
        try
        {
            Assert.Equal(Png, await DwgThumbnailExtractor.ExtractAsync(path, CancellationToken.None));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(".dwg", true)]
    [InlineData(".DWG", true)]
    [InlineData(".dxf", false)]
    [InlineData(null, false)]
    public void HandlesOnlyDwg(string? ext, bool expected) => Assert.Equal(expected, DwgThumbnailExtractor.IsDwg(ext));
}
