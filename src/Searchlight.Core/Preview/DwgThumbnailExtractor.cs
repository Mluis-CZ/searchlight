using System.Buffers.Binary;

namespace Searchlight.Core.Preview;

/// <summary>
/// Reads the preview picture AutoCAD saves inside a DWG (the one Explorer-like tools show), so the
/// preview window can show the drawing at once while the full drawing loads. Reads only the file
/// header and the preview section (a few KB), never the whole drawing.
/// Layout (Open Design Specification): int32 preview address at 0x0D → 16-byte start sentinel,
/// int32 overall size, byte image count, then per image: code (1 header, 2 BMP/DIB, 3 WMF, 6 PNG),
/// int32 start, int32 size. PNG is preferred; a DIB gets a BITMAPFILEHEADER so it decodes as .bmp.
/// </summary>
public static class DwgThumbnailExtractor
{
    private static readonly byte[] StartSentinel =
        [0x1F, 0x25, 0x6D, 0x07, 0xD4, 0x36, 0x28, 0x28, 0x9D, 0x57, 0xCA, 0x3F, 0x9D, 0x44, 0x10, 0x2B];

    /// <summary>Writers that leave the address stale put the section early: scan this far for the sentinel.</summary>
    private const int ScanLimit = 1024 * 1024;

    /// <summary>Preview pictures are small; anything bigger is not one.</summary>
    private const int MaxImageBytes = 16 * 1024 * 1024;

    public static bool IsDwg(string? extension) => string.Equals(extension, ".dwg", StringComparison.OrdinalIgnoreCase);

    /// <summary>Opens the file (bounded by <see cref="PreviewFileAccess.StallTimeout"/>) and extracts the picture.</summary>
    public static async Task<byte[]?> ExtractAsync(string path, CancellationToken ct)
    {
        await using var stream = await PreviewFileAccess.OpenWithTimeoutAsync(
            () => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess),
            PreviewFileAccess.StallTimeout, ct).ConfigureAwait(false);
        return await Task.Run(() => Extract(stream), ct).WaitAsync(PreviewFileAccess.StallTimeout, ct).ConfigureAwait(false);
    }

    /// <summary>The PNG or BMP bytes of the preview, or null when the file has none (or isn't a DWG).</summary>
    public static byte[]? Extract(Stream stream)
    {
        try
        {
            var header = ReadAt(stream, 0, 0x11);
            if (header is null || header[0] != (byte)'A' || header[1] != (byte)'C')
            {
                return null;
            }
            var address = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0x0D));
            if (TryParseAt(stream, address) is { } found)
            {
                return found;
            }

            var head = ReadAt(stream, 0, (int)Math.Min(stream.Length, ScanLimit));
            if (head is null)
            {
                return null;
            }
            for (var i = head.AsSpan().IndexOf(StartSentinel); i >= 0;)
            {
                if (i != address && TryParseAt(stream, i) is { } scanned)
                {
                    return scanned;
                }
                var next = head.AsSpan(i + 1).IndexOf(StartSentinel);
                i = next < 0 ? -1 : i + 1 + next;
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static byte[]? TryParseAt(Stream stream, long offset)
    {
        if (offset <= 0 || offset + StartSentinel.Length + 5 > stream.Length)
        {
            return null;
        }
        var head = ReadAt(stream, offset, StartSentinel.Length + 5);
        if (head is null || !head.AsSpan(0, StartSentinel.Length).SequenceEqual(StartSentinel))
        {
            return null;
        }
        int count = head[StartSentinel.Length + 4];
        if (count is <= 0 or > 16)
        {
            return null;
        }
        var table = ReadAt(stream, offset + head.Length, count * 9);
        if (table is null)
        {
            return null;
        }

        var entries = new (byte Code, long Start, int Size)[count];
        for (var i = 0; i < count; i++)
        {
            var e = table.AsSpan(i * 9);
            entries[i] = (e[0], BinaryPrimitives.ReadInt32LittleEndian(e[1..]), BinaryPrimitives.ReadInt32LittleEndian(e[5..]));
        }

        // Absolute offsets (classic layout); some writers instead stream payloads right after the table.
        return Pick(stream, entries, sequentialFrom: null)
            ?? Pick(stream, entries, sequentialFrom: offset + head.Length + table.Length);
    }

    private static byte[]? Pick(Stream stream, (byte Code, long Start, int Size)[] entries, long? sequentialFrom)
    {
        byte[]? bmp = null;
        var pos = sequentialFrom ?? 0;
        foreach (var (code, absolute, size) in entries)
        {
            var start = sequentialFrom is null ? absolute : pos;
            pos += Math.Max(0, size);
            if (code is not (2 or 6) || size is <= 0 or > MaxImageBytes || start <= 0)
            {
                continue;
            }
            var data = ReadAt(stream, start, size);
            if (data is null)
            {
                continue;
            }
            if (code == 6)
            {
                return IsPng(data) ? data : null;
            }
            bmp ??= DibToBmp(data);
        }
        return bmp;
    }

    private static bool IsPng(byte[] data) => data.Length > 8 && data[0] == 0x89 && data[1] == (byte)'P' && data[2] == (byte)'N' && data[3] == (byte)'G';

    /// <summary>Prepends the 14-byte BITMAPFILEHEADER a headerless DIB needs to be read as a .bmp file.</summary>
    private static byte[]? DibToBmp(byte[] dib)
    {
        if (dib.Length >= 2 && dib[0] == (byte)'B' && dib[1] == (byte)'M')
        {
            return dib; // already a .bmp file
        }
        if (dib.Length < 40)
        {
            return null;
        }
        var headerSize = BinaryPrimitives.ReadInt32LittleEndian(dib);
        if (headerSize is < 12 or > 124 || headerSize > dib.Length)
        {
            return null;
        }
        int bitCount = BinaryPrimitives.ReadInt16LittleEndian(dib.AsSpan(14));
        var compression = headerSize >= 20 ? BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(16)) : 0;
        var colorsUsed = headerSize >= 36 ? BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(32)) : 0;
        var paletteEntries = colorsUsed > 0 ? colorsUsed : bitCount <= 8 ? 1 << bitCount : 0;
        var masks = headerSize == 40 && compression == 3 ? 12 : 0; // BI_BITFIELDS after a v3 header
        var pixelOffset = 14 + headerSize + masks + paletteEntries * 4;
        if (pixelOffset > 14 + dib.Length)
        {
            return null;
        }

        var bmp = new byte[14 + dib.Length];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10), pixelOffset);
        dib.CopyTo(bmp, 14);
        return bmp;
    }

    private static byte[]? ReadAt(Stream stream, long offset, int count)
    {
        if (offset < 0 || count < 0 || offset + count > stream.Length)
        {
            return null;
        }
        stream.Position = offset;
        var buffer = new byte[count];
        stream.ReadExactly(buffer);
        return buffer;
    }
}
