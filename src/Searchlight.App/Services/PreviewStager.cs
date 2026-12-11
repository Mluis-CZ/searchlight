using Searchlight.Core.Preview;
using Searchlight.Core.Services;
using Microsoft.Extensions.Logging;
using Windows.Graphics.Imaging;

namespace Searchlight.App.Services;

/// <summary>
/// Copies the previewed file from the share into a local cache before the viewer reads it,
/// off the UI thread, cancellable, with a stall timeout. The viewer then reads a local file,
/// so the WebView never waits on the network. Copies stay in a 2 GB LRU cache (<see cref="PreviewCache"/>).
/// </summary>
internal static class PreviewStager
{
    private static readonly string CacheDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        LocalDatabaseConfig.ApplicationFolderName, "PreviewCache");

    /// <summary>Chromium can't decode these; they are converted to PNG with Windows' own codecs.</summary>
    private static readonly HashSet<string> TranscodeToPng = new(StringComparer.OrdinalIgnoreCase) { ".tif", ".tiff", ".heic" };

    private const uint MaxImageSide = 8192;

    /// <summary>2 GB of recent previews; an unchanged file opens again without touching the share.</summary>
    private const long CacheCapBytes = 2L * 1024 * 1024 * 1024;

    private static readonly PreviewCache Cache = new(CacheDir, CacheCapBytes);

    /// <summary>The copy currently shown, never evicted while trimming.</summary>
    private static string? _shown;

    public static async Task<string> StageAsync(string sourcePath, PreviewKind kind, IProgress<long>? progress, CancellationToken ct)
    {
        var ext = Path.GetExtension(sourcePath);
        long? maxBytes = kind == PreviewKind.Text ? PreviewPolicy.TextPreviewBytes + 1 : null;
        var convert = kind == PreviewKind.Image && TranscodeToPng.Contains(ext);

        await using var source = await PreviewFileAccess.OpenWithTimeoutAsync(
            () => new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                1, FileOptions.Asynchronous | FileOptions.SequentialScan),
            PreviewFileAccess.StallTimeout, ct).ConfigureAwait(false);
        var size = source.Length;
        var mtime = source is FileStream fs ? File.GetLastWriteTimeUtc(fs.SafeFileHandle) : File.GetLastWriteTimeUtc(sourcePath);
        var variant = maxBytes is { } max ? $"first {max} bytes" : null;
        var key = PreviewCache.KeyFor(sourcePath, size, mtime, variant);
        var pngKey = PreviewCache.KeyFor(Path.ChangeExtension(sourcePath, ".png"), size, mtime, "converted from " + ext);

        if (((convert ? Cache.TryGet(pngKey) : null) ?? Cache.TryGet(key)) is { } cached)
        {
            progress?.Report(size);
            return _shown = cached;
        }

        var temp = Cache.NewTempPath(key);
        try
        {
            await using (var dest = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1, FileOptions.Asynchronous))
            {
                await PreviewFileAccess.CopyWithStallTimeoutAsync(source, dest, maxBytes, PreviewFileAccess.StallTimeout, progress, ct)
                    .ConfigureAwait(false);
            }
        }
        catch
        {
            TryDelete(temp);
            throw;
        }

        if (convert)
        {
            try
            {
                var png = await ConvertToPngAsync(temp, Cache.NewTempPath(pngKey)).ConfigureAwait(false);
                TryDelete(temp);
                return _shown = Cache.Commit(png, pngKey);
            }
            catch (Exception ex)
            {
                // Missing codec (e.g. HEIC extension not installed): the viewer reports it and the
                // window falls back to the shell thumbnail.
                App.Log.Write(LogLevel.Information, "Preview", $"Image conversion failed for {ext}: {ex.Message}");
            }
        }

        _shown = Path.Combine(Cache.Directory, key);
        return Cache.Commit(temp, key);
    }

    /// <summary>Called once in the background: drops abandoned partial copies and keeps the cache under its cap.</summary>
    public static void Trim()
    {
        try
        {
            Cache.Trim(keep: _shown);
        }
        catch (Exception ex)
        {
            App.Log.Write(LogLevel.Information, "Preview", $"Preview cache trim failed: {ex.Message}");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
        }
    }

    private static async Task<string> ConvertToPngAsync(string path, string pngPath)
    {
        using (var input = File.OpenRead(path).AsRandomAccessStream())
        {
            var decoder = await BitmapDecoder.CreateAsync(input);
            var transform = new BitmapTransform();
            var longest = Math.Max(decoder.OrientedPixelWidth, decoder.OrientedPixelHeight);
            if (longest > MaxImageSide)
            {
                var scale = (double)MaxImageSide / longest;
                transform.ScaledWidth = (uint)Math.Max(1, decoder.PixelWidth * scale);
                transform.ScaledHeight = (uint)Math.Max(1, decoder.PixelHeight * scale);
                transform.InterpolationMode = BitmapInterpolationMode.Fant;
            }

            using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
            using var output = new FileStream(pngPath, FileMode.CreateNew, FileAccess.ReadWrite).AsRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
            encoder.SetSoftwareBitmap(bitmap);
            await encoder.FlushAsync();
        }

        return pngPath;
    }
}
