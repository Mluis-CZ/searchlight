using System.Buffers.Binary;
using System.Text;

namespace Searchlight.Core.Preview;

/// <summary>
/// Pulls the preview picture SolidWorks saves inside .sldprt/.sldasm/.slddrw files, so they can be
/// previewed without SolidWorks/eDrawings (the format itself is closed: no real 3D).
/// Older files are OLE compound files with a "PreviewPNG" (or DIB "Preview") stream; newer containers
/// are scanned for embedded PNG images and the largest structurally valid one wins.
/// Returns PNG or BMP bytes (both decodable by Windows imaging), or null.
/// </summary>
public static class SolidWorksPreviewExtractor
{
    /// <summary>Never scan more than the CAD size guard.</summary>
    public const long MaxScanBytes = PreviewPolicy.CadConfirmBytes;

    /// <summary>A preview picture larger than this is not plausible.</summary>
    public const int MaxImageBytes = 32 * 1024 * 1024;

    /// <summary>
    /// A PNG at least this wide or tall is taken as the preview at once, so the scan doesn't read the
    /// rest of a large file from the share (smaller PNGs are icons/swatches; the largest is kept).
    /// </summary>
    public const int PreviewMinSide = 256;

    private static readonly string[] Extensions = [".sldprt", ".sldasm", ".slddrw"];
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] OleSignature = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    public static bool IsSolidWorksFile(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            return false;
        }
        var ext = extension.StartsWith('.') ? extension : "." + extension;
        return Extensions.Contains(ext, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Reads the file off the calling thread; the returned task honours <paramref name="ct"/> even if a share read hangs.</summary>
    public static async Task<byte[]?> ExtractAsync(string path, CancellationToken ct)
    {
        var work = Task.Run(() =>
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024);
            return Extract(fs, ct);
        }, ct);
        return await work.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Extracts from a seekable stream positioned anywhere.</summary>
    public static byte[]? Extract(Stream stream, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!stream.CanSeek || !stream.CanRead)
        {
            throw new ArgumentException("Stream must be readable and seekable.", nameof(stream));
        }

        var head = new byte[8];
        stream.Position = 0;
        if (ReadFully(stream, head) == 8 && head.AsSpan().SequenceEqual(OleSignature))
        {
            try
            {
                var fromOle = new CompoundFile(stream, ct).FindPreview();
                if (fromOle is not null)
                {
                    return fromOle;
                }
            }
            catch (InvalidDataException)
            {
                // malformed compound file: fall through to the byte scan
            }
        }

        return ScanForLargestPng(stream, ct) ?? ScanForPreviewSection(stream, ct);
    }

    // ---- SolidWorks 2015+ sections: [14 00 06 00 08 00][u32][u32 crc][i32 stored][i32 size][i32 nameLen]
    //      [name, each byte nibble-swapped][stored bytes, raw deflate]. "PreviewPNG" holds the picture.

    private static readonly byte[] SectionMarker = [0x14, 0x00, 0x06, 0x00, 0x08, 0x00];
    private const int SectionHeaderBytes = 26;
    private const string PreviewSectionName = "PreviewPNG";

    private static byte[]? ScanForPreviewSection(Stream stream, CancellationToken ct)
    {
        var limit = Math.Min(stream.Length, MaxScanBytes);
        var buffer = new byte[1 << 20];
        long bufferStart = 0;
        byte[]? best = null;
        while (bufferStart < limit)
        {
            ct.ThrowIfCancellationRequested();
            stream.Position = bufferStart;
            var read = ReadFully(stream, buffer.AsSpan(0, (int)Math.Min(buffer.Length, limit - bufferStart)));
            if (read < SectionMarker.Length)
            {
                break;
            }
            var span = buffer.AsSpan(0, read);
            var from = 0;
            while (true)
            {
                var hit = span[from..].IndexOf(SectionMarker);
                if (hit < 0)
                {
                    break;
                }
                var at = bufferStart + from + hit;
                var png = TryReadPreviewSection(stream, at, limit);
                if (png is not null && (best is null || png.Length > best.Length))
                {
                    best = png;
                }
                from += hit + 1;
            }
            if (bufferStart + read >= limit)
            {
                break;
            }
            bufferStart += read - (SectionMarker.Length - 1); // markers straddling the edge
        }
        return best;
    }

    private static byte[]? TryReadPreviewSection(Stream stream, long at, long limit)
    {
        if (at + SectionHeaderBytes + PreviewSectionName.Length > limit)
        {
            return null;
        }
        Span<byte> header = stackalloc byte[SectionHeaderBytes + 10];
        stream.Position = at;
        if (ReadFully(stream, header) != header.Length)
        {
            return null;
        }
        var stored = BinaryPrimitives.ReadInt32LittleEndian(header[14..]);
        var size = BinaryPrimitives.ReadInt32LittleEndian(header[18..]);
        var nameLength = BinaryPrimitives.ReadInt32LittleEndian(header[22..]);
        if (nameLength != PreviewSectionName.Length || stored <= 0 || size <= 0 || size > MaxImageBytes || stored > MaxImageBytes
            || at + SectionHeaderBytes + nameLength + stored > limit)
        {
            return null;
        }
        for (var i = 0; i < nameLength; i++)
        {
            var c = header[SectionHeaderBytes + i];
            if ((byte)((c << 4) | (c >> 4)) != PreviewSectionName[i])
            {
                return null;
            }
        }
        var compressed = new byte[stored];
        if (ReadFully(stream, compressed) != stored)
        {
            return null;
        }
        try
        {
            using var inflate = new System.IO.Compression.DeflateStream(new MemoryStream(compressed), System.IO.Compression.CompressionMode.Decompress);
            var png = new byte[size];
            if (ReadFully(inflate, png) != size || !IsValidPng(png))
            {
                return null;
            }
            return png;
        }
        catch (InvalidDataException)
        {
            return null; // stale or partial entry
        }
    }

    // ---- Byte scan (SolidWorks 2015+ containers) ----

    private static byte[]? ScanForLargestPng(Stream stream, CancellationToken ct)
    {
        var limit = Math.Min(stream.Length, MaxScanBytes);
        const int bufferSize = 64 * 1024;
        var buffer = new byte[bufferSize + PngSignature.Length - 1];
        long bestPos = -1, bestLen = 0;
        long pos = 0; // absolute offset of buffer[0]
        var carry = 0;

        while (pos + carry < limit)
        {
            ct.ThrowIfCancellationRequested();
            stream.Position = pos + carry;
            var want = (int)Math.Min(bufferSize, limit - (pos + carry));
            var read = ReadFully(stream, buffer.AsSpan(carry, want));
            if (read == 0)
            {
                break;
            }
            var filled = carry + read;
            var span = buffer.AsSpan(0, filled);
            var searchFrom = 0;
            long skipTo = -1;
            while (true)
            {
                var hit = span[searchFrom..].IndexOf(PngSignature);
                if (hit < 0)
                {
                    break;
                }
                var at = pos + searchFrom + hit;
                var len = ValidatePngAt(stream, at, limit, ct);
                if (len > 0)
                {
                    if (IsPreviewSized(stream, at))
                    {
                        bestPos = at;
                        bestLen = len;
                        goto done;
                    }
                    if (len > bestLen)
                    {
                        bestPos = at;
                        bestLen = len;
                    }
                    skipTo = at + len;
                    break; // continue scanning after this image
                }
                searchFrom += hit + 1;
            }

            if (skipTo > 0)
            {
                pos = skipTo;
                carry = 0;
                continue;
            }

            // keep the last (signature length - 1) bytes so a signature across the edge is still found
            var keep = Math.Min(PngSignature.Length - 1, filled);
            span[(filled - keep)..].CopyTo(buffer);
            pos += filled - keep;
            carry = keep;
            if (read < want)
            {
                break;
            }
        }

    done:
        if (bestPos < 0)
        {
            return null;
        }
        var result = new byte[bestLen];
        stream.Position = bestPos;
        return ReadFully(stream, result) == result.Length ? result : null;
    }

    /// <summary>IHDR width/height (big-endian, right after the signature and IHDR length+type).</summary>
    private static bool IsPreviewSized(Stream stream, long pngStart)
    {
        Span<byte> dims = stackalloc byte[8];
        stream.Position = pngStart + 16;
        if (ReadFully(stream, dims) != 8)
        {
            return false;
        }
        var width = BinaryPrimitives.ReadUInt32BigEndian(dims);
        var height = BinaryPrimitives.ReadUInt32BigEndian(dims[4..]);
        return Math.Max(width, height) >= PreviewMinSide;
    }

    /// <summary>Walks the PNG chunks at <paramref name="start"/>, checking every CRC. Returns the total length or -1.</summary>
    private static long ValidatePngAt(Stream stream, long start, long limit, CancellationToken ct)
    {
        stream.Position = start + PngSignature.Length;
        Span<byte> head = stackalloc byte[8];
        Span<byte> crcBytes = stackalloc byte[4];
        var buf = new byte[16 * 1024];
        var first = true;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (ReadFully(stream, head) != 8)
            {
                return -1;
            }
            var len = BinaryPrimitives.ReadUInt32BigEndian(head);
            var type = head[4..8];
            if (len > MaxImageBytes || !IsChunkType(type) || (first && !type.SequenceEqual("IHDR"u8)))
            {
                return -1;
            }
            first = false;
            if (stream.Position + len + 4 - start > MaxImageBytes || stream.Position + len + 4 > limit)
            {
                return -1;
            }
            var crc = Crc32.Update(0xFFFFFFFFu, type);
            var remaining = (long)len;
            while (remaining > 0)
            {
                var n = ReadFully(stream, buf.AsSpan(0, (int)Math.Min(buf.Length, remaining)));
                if (n == 0)
                {
                    return -1;
                }
                crc = Crc32.Update(crc, buf.AsSpan(0, n));
                remaining -= n;
            }
            if (ReadFully(stream, crcBytes) != 4 || BinaryPrimitives.ReadUInt32BigEndian(crcBytes) != ~crc)
            {
                return -1;
            }
            if (type.SequenceEqual("IEND"u8))
            {
                return stream.Position - start;
            }
        }
    }

    private static bool IsChunkType(ReadOnlySpan<byte> type)
    {
        foreach (var b in type)
        {
            if (!((b >= 'A' && b <= 'Z') || (b >= 'a' && b <= 'z')))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsValidPng(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes, writable: false);
        return bytes.AsSpan().StartsWith(PngSignature) && ValidatePngAt(ms, 0, bytes.Length, CancellationToken.None) == bytes.Length;
    }

    /// <summary>Wraps a packed DIB (BITMAPINFOHEADER + pixels) in a BMP file header, or null if it isn't one.</summary>
    internal static byte[]? DibToBmp(byte[] dib)
    {
        if (dib.Length < 40)
        {
            return null;
        }
        var headerSize = BinaryPrimitives.ReadInt32LittleEndian(dib);
        var width = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(4));
        var height = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(8));
        var planes = BinaryPrimitives.ReadUInt16LittleEndian(dib.AsSpan(12));
        var bitCount = BinaryPrimitives.ReadUInt16LittleEndian(dib.AsSpan(14));
        var compression = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(16));
        var colorsUsed = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(32));
        if (headerSize is not (40 or 108 or 124) || planes != 1 || width is <= 0 or > 16384 ||
            height == 0 || Math.Abs((long)height) > 16384 || bitCount is not (1 or 4 or 8 or 16 or 24 or 32) || colorsUsed > 256)
        {
            return null;
        }
        long palette = colorsUsed != 0 ? colorsUsed : bitCount <= 8 ? 1u << bitCount : 0;
        long masks = compression == 3 && headerSize == 40 ? 12 : 0;
        var pixelOffset = 14 + headerSize + palette * 4 + masks;
        if (pixelOffset > 14 + dib.Length)
        {
            return null;
        }
        var bmp = new byte[14 + dib.Length];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10), (int)pixelOffset);
        dib.CopyTo(bmp, 14);
        return bmp;
    }

    private static int ReadFully(Stream stream, Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = stream.Read(buffer[total..]);
            if (n == 0)
            {
                break;
            }
            total += n;
        }
        return total;
    }

    // ---- Minimal read-only compound file (OLE / CFB) reader ----

    private sealed class CompoundFile
    {
        private const uint MaxRegSect = 0xFFFFFFFA;
        private const uint EndOfChain = 0xFFFFFFFE;

        private readonly Stream _stream;
        private readonly CancellationToken _ct;
        private readonly int _sectorSize;
        private readonly int _miniSectorSize;
        private readonly uint _miniCutoff;
        private readonly uint _firstMiniFat;
        private readonly uint[] _fat;
        private readonly List<(string Name, byte Type, uint Start, long Size)> _entries = [];

        public CompoundFile(Stream stream, CancellationToken ct)
        {
            _stream = stream;
            _ct = ct;
            var header = new byte[512];
            stream.Position = 0;
            if (ReadFully(stream, header) != 512)
            {
                throw new InvalidDataException("short header");
            }
            var sectorShift = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(30));
            var miniShift = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(32));
            if (sectorShift is not (9 or 12) || miniShift != 6)
            {
                throw new InvalidDataException("bad sector size");
            }
            _sectorSize = 1 << sectorShift;
            _miniSectorSize = 1 << miniShift;
            var fatCount = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(44));
            var firstDir = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(48));
            _miniCutoff = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(56));
            _firstMiniFat = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(60));
            var firstDifat = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(68));
            var difatCount = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(72));

            var maxSectors = stream.Length / _sectorSize + 1;
            if (fatCount > maxSectors || difatCount > maxSectors)
            {
                throw new InvalidDataException("bad counts");
            }

            // FAT sector list: 109 in the header, the rest in the DIFAT chain
            var fatSectors = new List<uint>();
            for (var i = 0; i < 109 && fatSectors.Count < fatCount; i++)
            {
                var s = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(76 + i * 4));
                if (s <= MaxRegSect)
                {
                    fatSectors.Add(s);
                }
            }
            var difat = firstDifat;
            var sector = new byte[_sectorSize];
            for (var d = 0; d < difatCount && difat <= MaxRegSect && fatSectors.Count < fatCount; d++)
            {
                ReadSector(difat, sector);
                var perSector = _sectorSize / 4 - 1;
                for (var i = 0; i < perSector && fatSectors.Count < fatCount; i++)
                {
                    var s = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(i * 4));
                    if (s <= MaxRegSect)
                    {
                        fatSectors.Add(s);
                    }
                }
                difat = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(perSector * 4));
            }

            _fat = new uint[fatSectors.Count * (_sectorSize / 4)];
            for (var f = 0; f < fatSectors.Count; f++)
            {
                _ct.ThrowIfCancellationRequested();
                ReadSector(fatSectors[f], sector);
                for (var i = 0; i < _sectorSize / 4; i++)
                {
                    _fat[f * (_sectorSize / 4) + i] = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(i * 4));
                }
            }

            var dir = ReadChain(firstDir, long.MaxValue, _fat, _sectorSize, ReadSector);
            for (var off = 0; off + 128 <= dir.Length; off += 128)
            {
                var e = dir.AsSpan(off, 128);
                var nameLen = BinaryPrimitives.ReadUInt16LittleEndian(e[64..]);
                var type = e[66];
                var name = nameLen is >= 2 and <= 64 ? Encoding.Unicode.GetString(e[..(nameLen - 2)]) : string.Empty;
                var start = BinaryPrimitives.ReadUInt32LittleEndian(e[116..]);
                var size = (long)BinaryPrimitives.ReadUInt64LittleEndian(e[120..]);
                if (_sectorSize == 512)
                {
                    size &= 0xFFFFFFFF; // v3: high dword is undefined
                }
                _entries.Add((name, type, start, size));
            }
            if (_entries.Count == 0 || _entries[0].Type != 5)
            {
                throw new InvalidDataException("no root entry");
            }
        }

        public byte[]? FindPreview()
        {
            byte[]? bestPng = null;
            foreach (var entry in _entries.Where(e => e.Type == 2 && e.Name.Equals("PreviewPNG", StringComparison.OrdinalIgnoreCase)))
            {
                var data = ReadStream(entry);
                if (data is not null && IsValidPng(data) && data.Length > (bestPng?.Length ?? 0))
                {
                    bestPng = data;
                }
            }
            if (bestPng is not null)
            {
                return bestPng;
            }
            foreach (var entry in _entries.Where(e => e.Type == 2 && e.Name.Equals("Preview", StringComparison.OrdinalIgnoreCase)))
            {
                var data = ReadStream(entry);
                if (data is null)
                {
                    continue;
                }
                if (data.AsSpan().StartsWith(PngSignature) && IsValidPng(data))
                {
                    return data;
                }
                var bmp = DibToBmp(data);
                if (bmp is not null)
                {
                    return bmp;
                }
            }
            return null;
        }

        private byte[]? ReadStream((string Name, byte Type, uint Start, long Size) entry)
        {
            if (entry.Size <= 0 || entry.Size > MaxImageBytes)
            {
                return null;
            }
            try
            {
                if (entry.Size >= _miniCutoff)
                {
                    return ReadChain(entry.Start, entry.Size, _fat, _sectorSize, ReadSector);
                }

                // Small stream: lives in the mini stream (the root entry's data), chained through the mini FAT
                var root = _entries[0];
                var miniStream = ReadChain(root.Start, root.Size, _fat, _sectorSize, ReadSector);
                var miniFatBytes = ReadChain(_firstMiniFat, long.MaxValue, _fat, _sectorSize, ReadSector);
                var miniFat = new uint[miniFatBytes.Length / 4];
                for (var i = 0; i < miniFat.Length; i++)
                {
                    miniFat[i] = BinaryPrimitives.ReadUInt32LittleEndian(miniFatBytes.AsSpan(i * 4));
                }
                return ReadChain(entry.Start, entry.Size, miniFat, _miniSectorSize, (s, buf) =>
                {
                    var off = (long)s * _miniSectorSize;
                    if (off + _miniSectorSize > miniStream.Length)
                    {
                        throw new InvalidDataException("mini sector out of range");
                    }
                    miniStream.AsSpan((int)off, _miniSectorSize).CopyTo(buf);
                });
            }
            catch (InvalidDataException)
            {
                return null;
            }
        }

        private void ReadSector(uint sector, byte[] buffer)
        {
            var offset = ((long)sector + 1) * _sectorSize;
            if (sector > MaxRegSect || offset >= _stream.Length)
            {
                throw new InvalidDataException("sector out of range");
            }
            _stream.Position = offset;
            var n = ReadFully(_stream, buffer);
            buffer.AsSpan(n).Clear(); // a final partial sector is legal
        }

        private byte[] ReadChain(uint start, long size, uint[] table, int sectorSize, Action<uint, byte[]> readSector)
        {
            var output = new MemoryStream();
            var sector = new byte[sectorSize];
            var current = start;
            var steps = 0;
            while (current != EndOfChain && output.Length < size)
            {
                _ct.ThrowIfCancellationRequested();
                if (current >= table.Length || ++steps > table.Length || output.Length > MaxImageBytes * 2L)
                {
                    throw new InvalidDataException("broken chain");
                }
                readSector(current, sector);
                output.Write(sector, 0, (int)Math.Min(sectorSize, size - output.Length));
                current = table[current];
            }
            if (size != long.MaxValue && output.Length < size)
            {
                throw new InvalidDataException("chain shorter than stream");
            }
            return output.ToArray();
        }
    }

    private static class Crc32
    {
        private static readonly uint[] Table = Build();

        private static uint[] Build()
        {
            var table = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                var c = n;
                for (var k = 0; k < 8; k++)
                {
                    c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                }
                table[n] = c;
            }
            return table;
        }

        public static uint Update(uint crc, ReadOnlySpan<byte> data)
        {
            foreach (var b in data)
            {
                crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
            }
            return crc;
        }
    }
}
