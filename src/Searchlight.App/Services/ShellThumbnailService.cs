using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Searchlight.App.Services;

/// <summary>
/// Asynchronously extracts native Windows Shell thumbnails/icons via IShellItemImageFactory (SIIGBF_INCACHEONLY).
/// Never runs during SQLite search queries and never blocks the UI thread.
/// </summary>
public static class ShellThumbnailService
{
    private static readonly ConcurrentDictionary<string, byte[]?> BgraCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, byte[]?> AppIconCache = new(StringComparer.OrdinalIgnoreCase);

    // Icon/thumbnail extraction runs on a small set of DEDICATED worker threads —
    // never the shared ThreadPool. UNC shell calls (SHCreateItemFromParsingName)
    // can block for seconds on unreachable shares; keeping them off the pool
    // prevents search tasks from starving behind icon work.
    private sealed record ThumbWork(
        Func<byte[]?> Work,
        TaskCompletionSource<byte[]?> Tcs,
        int Generation,
        CancellationToken Ct);

    private static readonly System.Threading.Channels.Channel<ThumbWork> ThumbQueue =
        System.Threading.Channels.Channel.CreateBounded<ThumbWork>(
            new System.Threading.Channels.BoundedChannelOptions(128)
            {
                FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest
            });

    private static int _thumbGeneration;
    private static int _thumbWorkersStarted;

    private static void EnsureThumbWorkers()
    {
        if (Interlocked.CompareExchange(ref _thumbWorkersStarted, 1, 0) != 0)
        {
            return;
        }

        for (var i = 0; i < 3; i++)
        {
            var worker = new Thread(ThumbWorkerLoop)
            {
                IsBackground = true,
                Name = $"SlThumb-{i}",
                Priority = ThreadPriority.BelowNormal
            };
            worker.Start();
        }
    }

    private static void ThumbWorkerLoop()
    {
        var reader = ThumbQueue.Reader;
        while (reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
        {
            while (reader.TryRead(out var item))
            {
                if (item.Ct.IsCancellationRequested ||
                    item.Generation != Volatile.Read(ref _thumbGeneration))
                {
                    item.Tcs.TrySetResult(null);
                    continue;
                }

                byte[]? pixels = null;
                try { pixels = item.Work(); } catch { }
                item.Tcs.TrySetResult(pixels);
            }
        }
    }

    /// <summary>
    /// Drops every queued icon job — called when the result list is replaced so stale
    /// rows don't keep worker threads busy. In-flight calls finish harmlessly.
    /// </summary>
    public static void CancelPendingThumbnails()
    {
        Interlocked.Increment(ref _thumbGeneration);
        while (ThumbQueue.Reader.TryRead(out var stale))
        {
            stale.Tcs.TrySetResult(null);
        }
    }

    private static bool IsUncPath(string path)
        => path.StartsWith(@"\\", StringComparison.Ordinal);

    private static Task<byte[]?> RunThumbWorkAsync(
        Func<byte[]?> work, bool uncSensitive, CancellationToken cancellationToken)
    {
        EnsureThumbWorkers();
        var tcs = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var reg = cancellationToken.Register(() => tcs.TrySetResult(null));
        _ = tcs.Task.ContinueWith(_ => reg.Dispose(), TaskScheduler.Default);

        // Network-touching calls are abandoned after 1.5s — the dedicated worker
        // may finish late, but the caller never waits on a blocked share.
        if (uncSensitive)
        {
            var timer = new System.Threading.Timer(
                _ => tcs.TrySetResult(null), null, 1500, Timeout.Infinite);
            _ = tcs.Task.ContinueWith(_ => timer.Dispose(), TaskScheduler.Default);
        }

        var item = new ThumbWork(work, tcs, Volatile.Read(ref _thumbGeneration), cancellationToken);
        if (!ThumbQueue.Writer.TryWrite(item))
        {
            item.Tcs.TrySetResult(null);
        }

        return tcs.Task;
    }

    /// <summary>
    /// "CacheOnlyUnc" (default: fast, local Windows thumbnail cache for UNC paths),
    /// "LiveAll" (extract live thumbnails from UNC paths too), or "IconsOnly" (disable shell thumbnails).
    /// </summary>
    public static string ThumbnailMode { get; set; } = "CacheOnlyUnc";

    // Final ImageSource per key (UI-thread only). One WriteableBitmap is shared by
    // every row with the same extension — a cache hit is a synchronous property set,
    // so rows render with their icon on the first frame instead of glyph→icon flicker.
    private static readonly Dictionary<string, ImageSource> ImageCache = new(StringComparer.OrdinalIgnoreCase);

    public static void ClearCache()
    {
        BgraCache.Clear();
        ImageCache.Clear();
    }

    private static string IconKey(string fullPath, string? extension, bool isDirectory, int pixelSize)
    {
        if (isDirectory)
        {
            return $"dir|{pixelSize}";
        }
        var ext = string.IsNullOrWhiteSpace(extension) ? System.IO.Path.GetExtension(fullPath) : extension;
        return string.IsNullOrWhiteSpace(ext) ? $"file|{pixelSize}" : $"ext|{ext.ToLowerInvariant()}|{pixelSize}";
    }

    /// <summary>
    /// Synchronous fast path: returns the icon immediately when a per-path thumbnail
    /// or per-extension icon has already been resolved. Call on the UI thread.
    /// </summary>
    public static ImageSource? TryGetCachedIcon(string fullPath, string? extension, bool isDirectory, int pixelSize)
    {
        if (ImageCache.TryGetValue($"thumb|{fullPath}|{pixelSize}", out var thumb))
        {
            return thumb;
        }
        return ImageCache.TryGetValue(IconKey(fullPath, extension, isDirectory, pixelSize), out var icon) ? icon : null;
    }

    /// <summary>
    /// Full resolution chain (cached shell thumbnail → file-type icon → associated app
    /// icon → stock icon). The result is memoised as an ImageSource so subsequent rows
    /// with the same extension hit <see cref="TryGetCachedIcon"/> synchronously.
    /// </summary>
    public static async Task<ImageSource?> ResolveIconAsync(
        string fullPath, string? extension, bool isDirectory, int pixelSize, CancellationToken ct = default)
    {
        var cached = TryGetCachedIcon(fullPath, extension, isDirectory, pixelSize);
        if (cached is not null)
        {
            return cached;
        }

        var thumb = await TryLoadCachedShellThumbnailAsync(fullPath, pixelSize, ct).ConfigureAwait(true);
        if (thumb is not null)
        {
            ImageCache[$"thumb|{fullPath}|{pixelSize}"] = thumb;
            return thumb;
        }

        var icon = await TryLoadFileTypeIconAsync(fullPath, extension, isDirectory, pixelSize, ct).ConfigureAwait(true);
        if (icon is null && !string.Equals(ThumbnailMode, "IconsOnly", StringComparison.OrdinalIgnoreCase))
        {
            icon = await TryLoadAssociatedAppIconAsync(fullPath, extension, isDirectory, pixelSize, ct).ConfigureAwait(true);
        }
        icon ??= await TryLoadSystemStockIconAsync(isDirectory, pixelSize, ct).ConfigureAwait(true);

        if (icon is not null && !ct.IsCancellationRequested)
        {
            if (ImageCache.Count > 1024)
            {
                ImageCache.Clear();
            }
            ImageCache[IconKey(fullPath, extension, isDirectory, pixelSize)] = icon;
        }
        return icon;
    }

    // DWGs without a saved picture: don't read their header again on every scroll
    private static readonly ConcurrentDictionary<string, byte> NoDwgPicture = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The picture AutoCAD saves inside a DWG, or SolidWorks inside a part/assembly/drawing (what Explorer shows when a DWG thumbnail handler is
    /// installed; Windows has none by default), for the preview panel. Reads a few KB of the file. Network files only in
    /// "LiveAll" mode, like live shell thumbnails.
    /// </summary>
    public static async Task<ImageSource?> TryLoadSavedPictureAsync(
        string fullPath, string? extension, bool isDirectory, int pixelSize, CancellationToken ct)
    {
        var ext = extension ?? System.IO.Path.GetExtension(fullPath);
        var isDwg = Searchlight.Core.Preview.DwgThumbnailExtractor.IsDwg(ext);
        if (isDirectory || !(isDwg || Searchlight.Core.Preview.SolidWorksPreviewExtractor.IsSolidWorksFile(ext))
            || string.Equals(ThumbnailMode, "IconsOnly", StringComparison.OrdinalIgnoreCase)
            || (IsUncPath(fullPath) && !string.Equals(ThumbnailMode, "LiveAll", StringComparison.OrdinalIgnoreCase))
            || NoDwgPicture.ContainsKey(fullPath))
        {
            return null;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var bytes = isDwg
                ? await Searchlight.Core.Preview.DwgThumbnailExtractor.ExtractAsync(fullPath, timeout.Token).ConfigureAwait(true)
                : await Searchlight.Core.Preview.SolidWorksPreviewExtractor.ExtractAsync(fullPath, timeout.Token).ConfigureAwait(true);
            if (bytes is null)
            {
                if (NoDwgPicture.Count > 4096)
                {
                    NoDwgPicture.Clear();
                }
                NoDwgPicture.TryAdd(fullPath, 0);
                return null;
            }

            var bitmap = new BitmapImage { DecodePixelWidth = pixelSize, DecodePixelType = DecodePixelType.Logical };
            using var ras = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            await ras.WriteAsync(bytes.AsBuffer());
            ras.Seek(0);
            await bitmap.SetSourceAsync(ras);
            return bitmap;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null; // locked, offline, timed out or not decodable: fall back to the icon
        }
    }

    public static async Task<ImageSource?> TryLoadCachedShellThumbnailAsync(
        string fullPath,
        int pixelSize = 44,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(fullPath) ||
            string.Equals(ThumbnailMode, "IconsOnly", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // Keyed by size too: a 48 px thumbnail written into a 96 px bitmap showed two cut-off copies
        var bgraKey = fullPath + "|" + pixelSize;
        if (!BgraCache.TryGetValue(bgraKey, out var pixels))
        {
            // UNC + not cached → never spawn a shell call: SHCreateItemFromParsingName
            // hits the network and can block for seconds on an unreachable share.
            if (IsUncPath(fullPath))
            {
                return null;
            }

            pixels = await RunThumbWorkAsync(
                () => ExtractShellBgraPixels(fullPath, pixelSize, iconOnly: false),
                uncSensitive: false,
                cancellationToken).ConfigureAwait(true);
            if (pixels is not null)
            {
                if (BgraCache.Count > 512)
                {
                    BgraCache.Clear();
                }
                BgraCache[bgraKey] = pixels;
            }
        }

        if (pixels is null || pixels.Length != pixelSize * pixelSize * 4 || cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        var bitmap = new WriteableBitmap(pixelSize, pixelSize);
        using var stream = bitmap.PixelBuffer.AsStream();
        await stream.WriteAsync(pixels, 0, pixels.Length, cancellationToken).ConfigureAwait(true);
        bitmap.Invalidate();
        return bitmap;
    }

    public static async Task<ImageSource?> TryLoadAssociatedAppIconAsync(
        string fullPath,
        string? extension,
        bool isDirectory,
        int pixelSize = 20,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return null;
        }

        var cacheKey = isDirectory
            ? $"__FOLDER_ICON_{pixelSize}__"
            : $"{(string.IsNullOrWhiteSpace(extension) ? fullPath : extension.ToLowerInvariant())}_{pixelSize}";

        if (!AppIconCache.TryGetValue(cacheKey, out var pixels))
        {
            if (IsUncPath(fullPath))
            {
                return null;
            }

            pixels = await RunThumbWorkAsync(
                () => ExtractShellBgraPixels(fullPath, pixelSize, iconOnly: true),
                uncSensitive: false,
                cancellationToken).ConfigureAwait(true);
            if (pixels is not null)
            {
                AppIconCache[cacheKey] = pixels;
            }
        }

        if (pixels is null || cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        var bitmap = new WriteableBitmap(pixelSize, pixelSize);
        using var stream = bitmap.PixelBuffer.AsStream();
        await stream.WriteAsync(pixels, 0, pixels.Length, cancellationToken).ConfigureAwait(true);
        bitmap.Invalidate();
        return bitmap;
    }

    /// <summary>
    /// Returns the real Windows file-type icon (folder icon for directories, registered
    /// extension icon for files) via SHGetFileInfo + SHGFI_USEFILEATTRIBUTES — a pure
    /// registry lookup that never touches the file system, so it's instant and does no
    /// network I/O even for UNC paths. Used as the fallback when no thumbnail is cached,
    /// replacing generic vector glyphs in every mode except "IconsOnly".
    /// </summary>
    public static async Task<ImageSource?> TryLoadFileTypeIconAsync(
        string fullPath,
        string? extension,
        bool isDirectory,
        int pixelSize = 44,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(fullPath) ||
            string.Equals(ThumbnailMode, "IconsOnly", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var ext = isDirectory ? string.Empty : (extension ?? System.IO.Path.GetExtension(fullPath)).ToLowerInvariant();
        var cacheKey = $"__FILETYPE_{(isDirectory ? "DIR" : ext)}_{pixelSize}__";

        if (!AppIconCache.TryGetValue(cacheKey, out var pixels))
        {
            pixels = await RunThumbWorkAsync(
                () => ExtractFileTypeIconBgraPixels(fullPath, isDirectory, pixelSize),
                uncSensitive: false,
                cancellationToken).ConfigureAwait(true);
            if (pixels is not null)
            {
                AppIconCache[cacheKey] = pixels;
            }
        }

        if (pixels is null || cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        var bitmap = new WriteableBitmap(pixelSize, pixelSize);
        using var stream = bitmap.PixelBuffer.AsStream();
        await stream.WriteAsync(pixels, 0, pixels.Length, cancellationToken).ConfigureAwait(true);
        bitmap.Invalidate();
        return bitmap;
    }

    /// <summary>
    /// Bulletproof last-resort icon: extracts the stock folder/document icon straight from
    /// system32\imageres.dll via ExtractIconEx — fully local, works for any path including
    /// unreachable UNC shares where both registry and shell-item lookups fail.
    /// </summary>
    public static async Task<ImageSource?> TryLoadSystemStockIconAsync(
        bool isDirectory,
        int pixelSize = 44,
        CancellationToken cancellationToken = default)
    {
        if (string.Equals(ThumbnailMode, "IconsOnly", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var cacheKey = $"__STOCK_{(isDirectory ? "DIR" : "FILE")}_{pixelSize}__";
        if (!AppIconCache.TryGetValue(cacheKey, out var pixels))
        {
            pixels = await RunThumbWorkAsync(
                () => ExtractStockIconBgraPixels(isDirectory, pixelSize),
                uncSensitive: false,
                cancellationToken).ConfigureAwait(true);
            if (pixels is not null)
            {
                AppIconCache[cacheKey] = pixels;
            }
        }

        if (pixels is null || cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        var bitmap = new WriteableBitmap(pixelSize, pixelSize);
        using var stream = bitmap.PixelBuffer.AsStream();
        await stream.WriteAsync(pixels, 0, pixels.Length, cancellationToken).ConfigureAwait(true);
        bitmap.Invalidate();
        return bitmap;
    }

    /// <summary>
    /// Loads the native Windows 11 folder preview for a SearchRoot path, or falls back to the
    /// native Windows 11 3D yellow folder icon when a UNC share is offline.
    /// </summary>
    public static async Task<ImageSource?> TryLoadLocationFolderIconAsync(
        string fullPath,
        int pixelSize = 48,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(fullPath))
        {
            var preview = await TryLoadCachedShellThumbnailAsync(fullPath, pixelSize, cancellationToken).ConfigureAwait(true);
            if (preview is not null)
            {
                return preview;
            }
        }

        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return await TryLoadAssociatedAppIconAsync(winDir, null, isDirectory: true, pixelSize: pixelSize, cancellationToken).ConfigureAwait(true);
    }

    private static byte[]? ExtractShellBgraPixels(string fullPath, int size, bool iconOnly)
    {
        nint hBitmap = 0;
        IShellItemImageFactory? factory = null;
        try
        {
            var iid = new Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b");
            int hr = SHCreateItemFromParsingName(fullPath, 0, ref iid, out factory);
            if (hr != 0 || factory is null)
            {
                return null;
            }

            uint flags;
            if (iconOnly)
            {
                flags = (uint)(SIIGBF.SIIGBF_ICONONLY | SIIGBF.SIIGBF_RESIZETOFIT);
            }
            else
            {
                bool isUnc = fullPath.StartsWith(@"\\", StringComparison.Ordinal);
                bool liveUnc = string.Equals(ThumbnailMode, "LiveAll", StringComparison.OrdinalIgnoreCase);
                flags = (isUnc && !liveUnc)
                    ? (uint)(SIIGBF.SIIGBF_INCACHEONLY | SIIGBF.SIIGBF_RESIZETOFIT)
                    : (uint)(SIIGBF.SIIGBF_RESIZETOFIT);
            }

            hr = factory.GetImage(new SIZE(size, size), flags, out hBitmap);
            if (hr != 0 || hBitmap == 0)
            {
                return null;
            }

            return ConvertHBitmapToBgra(hBitmap, size, size);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hBitmap != 0)
            {
                DeleteObject(hBitmap);
            }
            if (factory is not null)
            {
                Marshal.ReleaseComObject(factory);
            }
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> TypeNames = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>"PDF Document", "File folder"… as Explorer names the type. Registry only, the file is never opened.</summary>
    public static string GetTypeName(string fullPath, string? extension, bool isDirectory)
    {
        var key = isDirectory ? "<dir>" : (extension ?? System.IO.Path.GetExtension(fullPath));
        return TypeNames.GetOrAdd(key, _ =>
        {
            var shfi = new SHFILEINFO();
            uint attrs = isDirectory ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL;
            var probe = isDirectory ? "folder" : "file" + key;
            var ok = SHGetFileInfo(probe, attrs, ref shfi, (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_TYPENAME | SHGFI_USEFILEATTRIBUTES) != 0;
            return ok && !string.IsNullOrWhiteSpace(shfi.szTypeName)
                ? shfi.szTypeName
                : (string.IsNullOrEmpty(key) ? "File" : key.TrimStart('.').ToUpperInvariant() + " file");
        });
    }

    /// <summary>
    /// SHGetFileInfo with SHGFI_USEFILEATTRIBUTES — registry-only icon lookup, no file access.
    /// Draws the returned HICON into a 32bpp DIB section to preserve alpha, then reads BGRA.
    /// </summary>
    private static byte[]? ExtractFileTypeIconBgraPixels(string fullPath, bool isDirectory, int size)
    {
        var shfi = new SHFILEINFO();
        uint attrs = isDirectory ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL;
        uint flags = SHGFI_ICON | SHGFI_USEFILEATTRIBUTES | (size <= 24 ? SHGFI_SMALLICON : SHGFI_LARGEICON);

        var result = SHGetFileInfo(fullPath, attrs, ref shfi, (uint)Marshal.SizeOf<SHFILEINFO>(), flags);
        if (result == 0 || shfi.hIcon == 0)
        {
            return null;
        }

        nint screenDc = 0;
        nint hdc = 0;
        nint hBmp = 0;
        try
        {
            screenDc = GetDC(0);
            hdc = CreateCompatibleDC(screenDc);
            if (hdc == 0)
            {
                return null;
            }

            var bmi = new BITMAPINFO
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFO>(),
                biWidth = size,
                biHeight = -size, // top-down
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0 // BI_RGB
            };

            hBmp = CreateDIBSection(hdc, ref bmi, 0, out _, 0, 0);
            if (hBmp == 0)
            {
                return null;
            }

            var oldBmp = SelectObject(hdc, hBmp);
            DrawIconEx(hdc, 0, 0, shfi.hIcon, size, size, 0, 0, DI_NORMAL);

            byte[] pixels = new byte[size * size * 4];
            int scanLines = GetDIBits(hdc, hBmp, 0, (uint)size, pixels, ref bmi, 0);
            SelectObject(hdc, oldBmp);
            return scanLines > 0 ? pixels : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hBmp != 0) DeleteObject(hBmp);
            if (hdc != 0) DeleteDC(hdc);
            if (screenDc != 0) ReleaseDC(0, screenDc);
            DestroyIcon(shfi.hIcon);
        }
    }

    /// <summary>
    /// Extracts a stock icon from imageres.dll (index 3 = folder, 15 = document) via
    /// ExtractIconEx — always local, always succeeds regardless of the item's path.
    /// </summary>
    private static byte[]? ExtractStockIconBgraPixels(bool isDirectory, int size)
    {
        var dll = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "imageres.dll");
        int index = isDirectory ? 3 : 15;

        var icons = new nint[1];
        ExtractIconEx(dll, index, null, icons, 1);
        var hIcon = icons[0];
        if (hIcon == 0)
        {
            return null;
        }

        nint screenDc = 0;
        nint hdc = 0;
        nint hBmp = 0;
        try
        {
            screenDc = GetDC(0);
            hdc = CreateCompatibleDC(screenDc);
            if (hdc == 0)
            {
                return null;
            }

            var bmi = new BITMAPINFO
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFO>(),
                biWidth = size,
                biHeight = -size,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            };

            hBmp = CreateDIBSection(hdc, ref bmi, 0, out _, 0, 0);
            if (hBmp == 0)
            {
                return null;
            }

            var oldBmp = SelectObject(hdc, hBmp);
            DrawIconEx(hdc, 0, 0, hIcon, size, size, 0, 0, DI_NORMAL);

            byte[] pixels = new byte[size * size * 4];
            int scanLines = GetDIBits(hdc, hBmp, 0, (uint)size, pixels, ref bmi, 0);
            SelectObject(hdc, oldBmp);
            return scanLines > 0 ? pixels : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hBmp != 0) DeleteObject(hBmp);
            if (hdc != 0) DeleteDC(hdc);
            if (screenDc != 0) ReleaseDC(0, screenDc);
            DestroyIcon(hIcon);
        }
    }

    private static byte[]? ConvertHBitmapToBgra(nint hBitmap, int width, int height)
    {
        nint hdc = GetDC(0);
        if (hdc == 0)
        {
            return null;
        }

        try
        {
            var bmi = new BITMAPINFO
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFO>(),
                biWidth = width,
                biHeight = -height, // top-down DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0 // BI_RGB
            };

            byte[] pixels = new byte[width * height * 4];
            int scanLines = GetDIBits(hdc, hBitmap, 0, (uint)height, pixels, ref bmi, 0);
            return scanLines > 0 ? pixels : null;
        }
        finally
        {
            ReleaseDC(0, hdc);
        }
    }

    [Flags]
    private enum SIIGBF : uint
    {
        SIIGBF_RESIZETOFIT = 0x00,
        SIIGBF_BIGGERSIZEOK = 0x01,
        SIIGBF_MEMORYONLY = 0x02,
        SIIGBF_ICONONLY = 0x04,
        SIIGBF_THUMBNAILONLY = 0x08,
        SIIGBF_INCACHEONLY = 0x10
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE(int cx, int cy)
    {
        public int cx = cx;
        public int cy = cy;
    }

    [ComImport]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(SIZE size, uint flags, out nint phbm);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        nint pbc,
        ref Guid riid,
        out IShellItemImageFactory? ppv);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint hObject);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hWnd, nint hDC);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(
        nint hdc,
        nint hbmp,
        uint uStartScan,
        uint cScanLines,
        [Out] byte[] lpvBits,
        ref BITMAPINFO lpbi,
        uint uUsage);

    private const uint SHGFI_ICON = 0x000000100;
    private const uint SHGFI_LARGEICON = 0x000000000;
    private const uint SHGFI_SMALLICON = 0x000000001;
    private const uint SHGFI_USEFILEATTRIBUTES = 0x000000010;
    private const uint SHGFI_TYPENAME = 0x000000400;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
    private const uint DI_NORMAL = 0x0003;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public nint hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SHGetFileInfo(
        string pszPath,
        uint dwFileAttributes,
        ref SHFILEINFO psfi,
        uint cbFileInfo,
        uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint hIcon);

    [DllImport("user32.dll")]
    private static extern bool DrawIconEx(
        nint hdc, int xLeft, int yTop, nint hIcon,
        int cxWidth, int cyWidth, uint istepIfAniCur, nint hbrFlickerFreeDraw, uint diFlags);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern nint CreateDIBSection(
        nint hdc, ref BITMAPINFO pbmi, uint iUsage, out nint ppvBits, nint hSection, uint dwOffset);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint hdc, nint hgdiobj);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(
        string lpszFile,
        int nIconIndex,
        [Out] nint[]? phiconLarge,
        [Out] nint[]? phiconSmall,
        uint nIcons);
}
