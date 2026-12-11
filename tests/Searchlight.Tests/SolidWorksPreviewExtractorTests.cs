using System.Buffers.Binary;
using System.Text;
using Searchlight.Core.Preview;

namespace Searchlight.Tests;

public sealed class SolidWorksPreviewExtractorTests
{
    [Theory]
    [InlineData(".SLDASM", true)]
    [InlineData(".sldprt", true)]
    [InlineData(".SldDrw", true)]
    [InlineData("sldasm", true)]
    [InlineData(".step", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsSolidWorksFile_MatchesCaseInsensitively(string? ext, bool expected) =>
        Assert.Equal(expected, SolidWorksPreviewExtractor.IsSolidWorksFile(ext));

    [Fact]
    public void Scan_ReturnsLargestOfTwoEmbeddedPngs()
    {
        var small = TestPng.Make(100);
        var large = TestPng.Make(5000);
        var blob = Concat(Noise(3000, 1), small, Noise(777, 2), large, Noise(1500, 3));

        var result = SolidWorksPreviewExtractor.Extract(new MemoryStream(blob));

        Assert.Equal(large, result);
    }

    [Fact]
    public void Scan_StopsAtFirstPreviewSizedPng_WithoutReadingTheRestOfTheFile()
    {
        var preview = TestPng.Make(2000, width: 640, height: 480);
        var later = TestPng.Make(9000); // bigger, but icon-sized (16x16)
        var blob = Concat(Noise(1000, 16), preview, Noise(3_000_000, 17), later);
        var stream = new FarthestReadStream(blob);

        var result = SolidWorksPreviewExtractor.Extract(stream);

        Assert.Equal(preview, result);
        Assert.True(stream.Farthest < 200_000, $"read up to {stream.Farthest}");
    }

    [Fact]
    public void Scan_FindsPngAcrossReadBufferBoundaries()
    {
        var png = TestPng.Make(200_000);
        // Signature straddles the 64 KB scan buffer edge
        var blob = Concat(Noise(65_536 - 3, 4), png, Noise(10, 5));

        Assert.Equal(png, SolidWorksPreviewExtractor.Extract(new MemoryStream(blob)));
    }

    [Fact]
    public void Scan_IgnoresTruncatedPng()
    {
        var valid = TestPng.Make(300);
        var truncated = TestPng.Make(9000)[..4000];
        var blob = Concat(Noise(100, 6), valid, Noise(100, 7), truncated);

        Assert.Equal(valid, SolidWorksPreviewExtractor.Extract(new MemoryStream(blob)));
    }

    [Fact]
    public void Scan_IgnoresPngWithBadCrc()
    {
        var corrupt = TestPng.Make(800);
        corrupt[40] ^= 0xFF; // inside IDAT data
        Assert.Null(SolidWorksPreviewExtractor.Extract(new MemoryStream(Concat(Noise(50, 8), corrupt))));
    }

    [Fact]
    public void Scan_NoPng_ReturnsNull() =>
        Assert.Null(SolidWorksPreviewExtractor.Extract(new MemoryStream(Noise(20_000, 9))));

    [Fact]
    public void Ole_ReadsPreviewPngStreamFollowingTheFatChain()
    {
        var png = TestPng.Make(6000); // > 4096: regular sectors, not the mini stream
        var file = TestCfb.Build(("Contents", Noise(9000, 10)), ("PreviewPNG", png), interleave: true);

        Assert.Equal(png, SolidWorksPreviewExtractor.Extract(new MemoryStream(file)));
    }

    [Fact]
    public void Ole_FallsBackToPreviewDibAsBmp()
    {
        var dib = TestCfb.MakeDib(width: 40, height: 40); // 4840 bytes: regular sectors
        var file = TestCfb.Build(("Preview", dib), ("Other", Noise(5000, 11)), interleave: false);

        var result = SolidWorksPreviewExtractor.Extract(new MemoryStream(file));

        Assert.NotNull(result);
        Assert.Equal((byte)'B', result![0]);
        Assert.Equal((byte)'M', result[1]);
        Assert.Equal(14 + dib.Length, BinaryPrimitives.ReadInt32LittleEndian(result.AsSpan(2)));
        Assert.Equal(14 + 40, BinaryPrimitives.ReadInt32LittleEndian(result.AsSpan(10))); // 24-bit: no palette
        Assert.Equal(dib, result[14..]);
    }

    [Fact]
    public void Ole_WithoutPreviewStreams_ReturnsNull()
    {
        var file = TestCfb.Build(("Contents", Noise(6000, 12)), ("Other", Noise(5000, 13)), interleave: false);
        Assert.Null(SolidWorksPreviewExtractor.Extract(new MemoryStream(file)));
    }

    [Fact]
    public void Extract_HonoursCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            SolidWorksPreviewExtractor.Extract(new MemoryStream(Noise(200_000, 14)), cts.Token));
    }

    [Fact]
    public async Task ExtractAsync_ReadsFromDisk()
    {
        var png = TestPng.Make(1234);
        var path = Path.Combine(Path.GetTempPath(), $"sl-sw-{Guid.NewGuid():N}.SLDPRT");
        await File.WriteAllBytesAsync(path, Concat(Noise(999, 15), png));
        try
        {
            Assert.Equal(png, await SolidWorksPreviewExtractor.ExtractAsync(path, CancellationToken.None));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static byte[] Noise(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        // Make sure random noise never contains a PNG signature by accident
        for (var i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] == 0x89)
            {
                bytes[i] = 0x88;
            }
        }
        return bytes;
    }

    [Fact]
    public void Container2015_FindsDeflatedPreviewPngSection()
    {
        // SolidWorks 2015+ stores PreviewPNG as a raw-deflate section with a nibble-swapped name
        // compressible payloads: deflate really compresses, so no PNG bytes appear raw in the file
        var preview = TestPng.Make(3000, width: 512, height: 384, compressible: true);
        var decoy = TestPng.Make(9000, width: 800, height: 600, compressible: true);
        var blob = Concat(
            Noise(500, 21),
            Sw2015Section("PreviewPNG", [1, 2, 3, 4, 5], deflate: false), // stale/garbage entry
            Noise(4000, 22),
            Sw2015Section("Contents/Decoy", decoy),
            Noise(3000, 23),
            Sw2015Section("PreviewPNG", preview),
            Noise(200, 24));

        Assert.DoesNotContain(TestPng.Signature, Windows(blob));
        Assert.Equal(preview, SolidWorksPreviewExtractor.Extract(new MemoryStream(blob)));
    }

    [Fact]
    public void Container2015_StoredUncompressedSection_IsRead()
    {
        var preview = TestPng.Make(200, width: 300, height: 300, compressible: true);
        var blob = Concat(Noise(100, 28), Sw2015Section("PreviewPNG", preview, deflate: false), Noise(100, 29));
        Assert.Equal(preview, SolidWorksPreviewExtractor.Extract(new MemoryStream(blob)));
    }

    private static IEnumerable<string> Windows(byte[] blob)
    {
        for (var i = 0; i + 8 <= blob.Length; i++)
        {
            yield return Convert.ToHexString(blob, i, 8);
        }
    }

    [Fact]
    public void Container2015_NoPreviewSection_ReturnsNull()
    {
        var blob = Concat(Noise(2000, 25), Sw2015Section("Contents/Config-0", Noise(800, 26)), Noise(100, 27));
        Assert.Null(SolidWorksPreviewExtractor.Extract(new MemoryStream(blob)));
    }

    private static byte[] Sw2015Section(string name, byte[] data, bool deflate = true)
    {
        byte[] stored = data;
        if (deflate)
        {
            var ms = new MemoryStream();
            using (var z = new System.IO.Compression.DeflateStream(ms, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            {
                z.Write(data);
            }
            stored = ms.ToArray();
        }
        var nameBytes = Encoding.ASCII.GetBytes(name).Select(c => (byte)((c << 4) | (c >> 4))).ToArray();
        var header = new byte[26];
        new byte[] { 0x14, 0x00, 0x06, 0x00, 0x08, 0x00 }.CopyTo(header, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(6), 0x7ff13fdf);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(10), 0x12345678);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(14), stored.Length);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(18), data.Length);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(22), nameBytes.Length);
        return Concat(header, nameBytes, stored);
    }

    private static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    private sealed class FarthestReadStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public long Farthest { get; private set; }

        public override int Read(Span<byte> buffer)
        {
            var n = base.Read(buffer);
            Farthest = Math.Max(Farthest, Position);
            return n;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = base.Read(buffer, offset, count);
            Farthest = Math.Max(Farthest, Position);
            return n;
        }
    }

    internal static class TestPng
    {
        public static readonly string Signature = "89504E470D0A1A0A";

        /// <summary>Structurally valid PNG (correct chunk CRCs) whose IDAT carries <paramref name="payload"/> bytes.</summary>
        public static byte[] Make(int payload, int width = 16, int height = 16, bool compressible = false)
        {
            var ms = new MemoryStream();
            ms.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
            var ihdr = new byte[13];
            BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
            BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), height);
            ihdr[8] = 8;
            ihdr[9] = 2;
            Chunk(ms, "IHDR", ihdr);
            var data = new byte[payload];
            if (!compressible)
            {
                new Random(payload).NextBytes(data);
            }
            Chunk(ms, "IDAT", data);
            Chunk(ms, "IEND", []);
            return ms.ToArray();
        }

        private static void Chunk(Stream s, string type, byte[] data)
        {
            Span<byte> len = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
            s.Write(len);
            var typeAndData = Encoding.ASCII.GetBytes(type).Concat(data).ToArray();
            s.Write(typeAndData);
            BinaryPrimitives.WriteUInt32BigEndian(len, Crc32(typeAndData));
            s.Write(len);
        }

        private static uint Crc32(byte[] bytes)
        {
            var crc = 0xFFFFFFFFu;
            foreach (var b in bytes)
            {
                crc ^= b;
                for (var k = 0; k < 8; k++)
                {
                    crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
                }
            }
            return ~crc;
        }
    }

    /// <summary>Minimal compound-file (OLE, v3, 512-byte sectors) writer for streams of at least 4096 bytes.</summary>
    internal static class TestCfb
    {
        private const uint Free = 0xFFFFFFFF, EndOfChain = 0xFFFFFFFE, FatSect = 0xFFFFFFFD;

        public static byte[] MakeDib(int width, int height)
        {
            var stride = (width * 3 + 3) & ~3;
            var dib = new byte[40 + stride * height];
            BinaryPrimitives.WriteInt32LittleEndian(dib, 40);
            BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4), width);
            BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8), height);
            BinaryPrimitives.WriteInt16LittleEndian(dib.AsSpan(12), 1);
            BinaryPrimitives.WriteInt16LittleEndian(dib.AsSpan(14), 24);
            for (var i = 40; i < dib.Length; i++)
            {
                dib[i] = (byte)i;
            }
            return dib;
        }

        public static byte[] Build((string Name, byte[] Data) a, (string Name, byte[] Data) b, bool interleave)
        {
            var aSectors = Split(a.Data);
            var bSectors = Split(b.Data);
            // Sector 0 = FAT, sector 1 = directory, then data
            var order = new List<(int Stream, int Index)>();
            if (interleave)
            {
                for (var i = 0; i < Math.Max(aSectors.Count, bSectors.Count); i++)
                {
                    if (i < bSectors.Count) order.Add((1, i));
                    if (i < aSectors.Count) order.Add((0, i));
                }
            }
            else
            {
                order.AddRange(aSectors.Select((_, i) => (0, i)));
                order.AddRange(bSectors.Select((_, i) => (1, i)));
            }
            var sectorOf = order.Select((o, pos) => (o, sector: pos + 2)).ToDictionary(x => x.o, x => (uint)x.sector);
            var fat = Enumerable.Repeat(Free, 128).ToArray();
            fat[0] = FatSect;
            fat[1] = EndOfChain;
            void Chain(int stream, int count)
            {
                for (var i = 0; i < count; i++)
                {
                    fat[sectorOf[(stream, i)]] = i + 1 < count ? sectorOf[(stream, i + 1)] : EndOfChain;
                }
            }
            Chain(0, aSectors.Count);
            Chain(1, bSectors.Count);
            if (order.Count + 2 > 128) throw new InvalidOperationException("test file too big");

            var header = new byte[512];
            new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }.CopyTo(header, 0);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(24), 0x3E);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(26), 3);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(28), 0xFFFE);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(30), 9);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(32), 6);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(44), 1); // FAT sectors
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(48), 1); // first directory sector
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(56), 4096);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(60), EndOfChain);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(68), EndOfChain);
            for (var i = 0; i < 109; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(76 + i * 4), i == 0 ? 0 : Free);
            }

            var fatSector = new byte[512];
            for (var i = 0; i < 128; i++) BinaryPrimitives.WriteUInt32LittleEndian(fatSector.AsSpan(i * 4), fat[i]);

            var dir = new byte[512];
            Entry(dir, 0, "Root Entry", 5, EndOfChain, 0, child: 1);
            Entry(dir, 1, a.Name, 2, sectorOf[(0, 0)], a.Data.Length, right: 2);
            Entry(dir, 2, b.Name, 2, sectorOf[(1, 0)], b.Data.Length);
            Entry(dir, 3, "", 0, 0, 0);

            var ms = new MemoryStream();
            ms.Write(header);
            ms.Write(fatSector);
            ms.Write(dir);
            foreach (var (stream, index) in order)
            {
                ms.Write((stream == 0 ? aSectors : bSectors)[index]);
            }
            return ms.ToArray();
        }

        private static List<byte[]> Split(byte[] data)
        {
            if (data.Length < 4096) throw new ArgumentException("test writer supports regular streams only");
            var list = new List<byte[]>();
            for (var off = 0; off < data.Length; off += 512)
            {
                var sector = new byte[512];
                Array.Copy(data, off, sector, 0, Math.Min(512, data.Length - off));
                list.Add(sector);
            }
            return list;
        }

        private static void Entry(byte[] dir, int index, string name, byte type, uint start, long size,
            uint child = Free, uint right = Free)
        {
            var e = dir.AsSpan(index * 128, 128);
            var nameBytes = Encoding.Unicode.GetBytes(name);
            nameBytes.CopyTo(e);
            BinaryPrimitives.WriteUInt16LittleEndian(e[64..], (ushort)(name.Length == 0 ? 0 : nameBytes.Length + 2));
            e[66] = type;
            BinaryPrimitives.WriteUInt32LittleEndian(e[68..], Free);
            BinaryPrimitives.WriteUInt32LittleEndian(e[72..], right);
            BinaryPrimitives.WriteUInt32LittleEndian(e[76..], child);
            BinaryPrimitives.WriteUInt32LittleEndian(e[116..], start);
            BinaryPrimitives.WriteUInt64LittleEndian(e[120..], (ulong)size);
        }
    }
}
