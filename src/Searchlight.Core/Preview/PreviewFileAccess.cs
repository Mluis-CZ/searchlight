using System.Collections.Frozen;
using System.Globalization;

namespace Searchlight.Core.Preview;

/// <summary>
/// Time-bounded reads of the previewed file. The share may be offline or slow: opening and
/// every read are bounded so the preview reports "couldn't reach the file" instead of hanging.
/// </summary>
public static class PreviewFileAccess
{
    /// <summary>No progress for this long while opening or reading → give up.</summary>
    public static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);

    private const int ChunkSize = 256 * 1024;

    /// <summary>
    /// Runs a (possibly blocking) open on the thread pool. On timeout the caller gets a
    /// <see cref="TimeoutException"/> at once; a stream that opens later is disposed.
    /// </summary>
    public static async Task<Stream> OpenWithTimeoutAsync(Func<Stream> open, TimeSpan timeout, CancellationToken ct)
    {
        var task = Task.Run(open, CancellationToken.None);
        try
        {
            return await task.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            _ = task.ContinueWith(t => t.Result.Dispose(), CancellationToken.None,
                TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
            throw;
        }
    }

    /// <summary>
    /// Copies up to <paramref name="maxBytes"/> (all when null). Each read must make progress
    /// within <paramref name="stallTimeout"/>, so a slow but moving copy of a big file is fine
    /// while a dead connection fails fast. Reports the running byte count.
    /// </summary>
    public static async Task<long> CopyWithStallTimeoutAsync(
        Stream source, Stream destination, long? maxBytes, TimeSpan stallTimeout,
        IProgress<long>? progress, CancellationToken ct)
    {
        var buffer = new byte[ChunkSize];
        long total = 0;
        var limit = maxBytes ?? long.MaxValue;
        while (total < limit)
        {
            ct.ThrowIfCancellationRequested();
            var want = (int)Math.Min(buffer.Length, limit - total);
            int read;
            using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                readCts.CancelAfter(stallTimeout);
                try
                {
                    // WaitAsync as well: a stream that ignores the token must not hang us either.
                    read = await source.ReadAsync(buffer.AsMemory(0, want), readCts.Token).AsTask()
                        .WaitAsync(stallTimeout, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException("The file stopped responding.");
                }
            }

            if (read == 0)
            {
                break;
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            total += read;
            progress?.Report(total);
        }

        return total;
    }
}

/// <summary>A single satisfiable byte range of an HTTP <c>Range</c> header.</summary>
public readonly record struct HttpRange(long Start, long End)
{
    public long Length => End - Start + 1;

    /// <summary>Parses <c>bytes=a-b</c>, <c>bytes=a-</c> and <c>bytes=-n</c>; multi-range is not supported.</summary>
    public static bool TryParse(string? header, long length, out HttpRange range)
    {
        range = default;
        if (string.IsNullOrWhiteSpace(header) || length <= 0)
        {
            return false;
        }

        var value = header.Trim();
        if (!value.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var spec = value[6..].Trim();
        if (spec.Contains(',', StringComparison.Ordinal))
        {
            return false;
        }

        var dash = spec.IndexOf('-', StringComparison.Ordinal);
        if (dash < 0)
        {
            return false;
        }

        var first = spec[..dash].Trim();
        var last = spec[(dash + 1)..].Trim();
        long start, end;
        if (first.Length == 0)
        {
            if (!long.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out var suffix) || suffix <= 0)
            {
                return false;
            }
            start = Math.Max(0, length - suffix);
            end = length - 1;
        }
        else
        {
            if (!long.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out start))
            {
                return false;
            }
            if (last.Length == 0)
            {
                end = length - 1;
            }
            else if (!long.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out end))
            {
                return false;
            }
            end = Math.Min(end, length - 1);
        }

        if (start >= length || start > end)
        {
            return false;
        }

        range = new HttpRange(start, end);
        return true;
    }
}

public static class PreviewContentTypes
{
    private static readonly FrozenDictionary<string, string> Map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [".stl"] = "model/stl", [".obj"] = "model/obj", [".gltf"] = "model/gltf+json", [".glb"] = "model/gltf-binary",
        [".3mf"] = "model/3mf", [".ply"] = "application/octet-stream", [".fbx"] = "application/octet-stream",
        [".step"] = "model/step", [".stp"] = "model/step", [".iges"] = "model/iges", [".igs"] = "model/iges",
        [".dwg"] = "image/vnd.dwg", [".dxf"] = "image/vnd.dxf",
        [".pdf"] = "application/pdf",
        [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".png"] = "image/png", [".bmp"] = "image/bmp",
        [".gif"] = "image/gif", [".tif"] = "image/tiff", [".tiff"] = "image/tiff", [".webp"] = "image/webp",
        [".svg"] = "image/svg+xml", [".heic"] = "image/heic",
        [".mp4"] = "video/mp4", [".m4v"] = "video/mp4", [".webm"] = "video/webm", [".mov"] = "video/quicktime",
        [".mp3"] = "audio/mpeg", [".wav"] = "audio/wav", [".m4a"] = "audio/mp4", [".ogg"] = "audio/ogg", [".flac"] = "audio/flac",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>MIME type for the viewer. Text kinds are always served as plain text (never rendered as HTML).</summary>
    public static string For(string? extension)
    {
        if (string.IsNullOrEmpty(extension))
        {
            return "application/octet-stream";
        }
        if (Map.TryGetValue(extension, out var type))
        {
            return type;
        }
        return PreviewPolicy.KindFor(extension, false) == PreviewKind.Text ? "text/plain" : "application/octet-stream";
    }
}

/// <summary>Read-only, seekable window [offset, offset + length) of another seekable stream.</summary>
public sealed class SubStream : Stream
{
    private readonly Stream _inner;
    private readonly long _offset;
    private readonly long _length;
    private long _position;

    public SubStream(Stream inner, long offset, long length)
    {
        ArgumentNullException.ThrowIfNull(inner);
        if (!inner.CanSeek || !inner.CanRead)
        {
            throw new ArgumentException("Inner stream must be readable and seekable.", nameof(inner));
        }
        _inner = inner;
        _offset = offset;
        _length = length;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set => _position = Math.Clamp(value, 0, _length);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var remaining = _length - _position;
        if (remaining <= 0)
        {
            return 0;
        }
        _inner.Position = _offset + _position;
        var read = _inner.Read(buffer[..(int)Math.Min(buffer.Length, remaining)]);
        _position += read;
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var remaining = _length - _position;
        if (remaining <= 0)
        {
            return 0;
        }
        _inner.Position = _offset + _position;
        var read = await _inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, remaining)], cancellationToken).ConfigureAwait(false);
        _position += read;
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override long Seek(long offset, SeekOrigin origin)
    {
        Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            _ => _length + offset,
        };
        return _position;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
        }
        base.Dispose(disposing);
    }
}
