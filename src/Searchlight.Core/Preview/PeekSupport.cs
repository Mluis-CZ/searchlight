namespace Searchlight.Core.Preview;

public enum PeekKind
{
    None,
    Model,
    Image,
    Pdf,
    Svg,
    Video,
    Dxf
}

/// <summary>
/// What the quick peek can show for a result, decided from the index (extension and size) without
/// touching the file: small 3D models, photos, SVG drawings, a frame of a video and the first page of PDFs.
/// </summary>
public static class PeekSupport
{
    public const long MaxImageBytes = 60L * 1024 * 1024;
    public const long MaxPdfBytes = 150L * 1024 * 1024;
    public const long MaxSvgBytes = 20L * 1024 * 1024;

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mov", ".wmv", ".avi", ".mkv", ".webm", ".mpg", ".mpeg", ".3gp"
    };

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jfif", ".png", ".bmp", ".gif", ".tif", ".tiff", ".webp", ".ico", ".heic", ".heif"
    };

    public static PeekKind KindOf(string? extension, long? size, bool isDirectory)
    {
        if (isDirectory || string.IsNullOrEmpty(extension) || size is not > 0)
        {
            return PeekKind.None;
        }
        if (MeshReader.CanPeek(extension, size, isDirectory))
        {
            return PeekKind.Model;
        }
        if (ImageExtensions.Contains(extension) && size <= MaxImageBytes)
        {
            return PeekKind.Image;
        }
        if (string.Equals(extension, ".pdf", StringComparison.OrdinalIgnoreCase) && size <= MaxPdfBytes)
        {
            return PeekKind.Pdf;
        }
        if (string.Equals(extension, ".svg", StringComparison.OrdinalIgnoreCase) && size <= MaxSvgBytes)
        {
            return PeekKind.Svg;
        }
        if (DxfSvgConverter.IsDxf(extension) && size <= DxfSvgConverter.MaxPeekBytes)
        {
            return PeekKind.Dxf;
        }
        if (VideoExtensions.Contains(extension))
        {
            return PeekKind.Video; // Windows makes the frame; the file is never read whole
        }
        return PeekKind.None;
    }
}
