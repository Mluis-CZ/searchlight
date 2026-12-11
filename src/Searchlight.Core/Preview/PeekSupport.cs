namespace Searchlight.Core.Preview;

public enum PeekKind
{
    None,
    Model,
    Image,
    Pdf
}

/// <summary>
/// What the quick peek can show for a result, decided from the index (extension and size) without
/// touching the file: small 3D models, photos and the first page of PDFs.
/// </summary>
public static class PeekSupport
{
    public const long MaxImageBytes = 60L * 1024 * 1024;
    public const long MaxPdfBytes = 150L * 1024 * 1024;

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
        return PeekKind.None;
    }
}
