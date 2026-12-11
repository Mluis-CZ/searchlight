using Searchlight.Core.Localization;

namespace Searchlight.Core.Models;

public sealed class SearchResult
{
    public long Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string FullPath { get; init; } = string.Empty;
    public string ParentPath { get; init; } = string.Empty;
    public long RootId { get; init; }
    public string RootName { get; init; } = string.Empty;
    public bool IsDirectory { get; init; }
    public string Extension { get; init; } = string.Empty;
    public long? Size { get; init; }
    public DateTime? ModifiedUtc { get; init; }
    public double Score { get; init; }

    /// <summary>Text around the match when the file was found by what is INSIDE it (null for name hits).</summary>
    public string? ContentSnippet { get; init; }

    public bool IsContentMatch => !string.IsNullOrEmpty(ContentSnippet);

    /// <summary>Small STL / GLB files get the quick 3D peek (size from the index, the file is not touched).</summary>
    public bool CanPeek3D => Searchlight.Core.Preview.MeshReader.CanPeek(Extension, Size, IsDirectory);

    /// <summary>What the quick peek shows: a 3D model, a photo or a PDF's first page (None = no eye button).</summary>
    public Searchlight.Core.Preview.PeekKind PeekKind => Searchlight.Core.Preview.PeekSupport.KindOf(Extension, Size, IsDirectory);

    public bool CanPeek => PeekKind != Searchlight.Core.Preview.PeekKind.None;

    /// <summary>Duplicates view: how many files share this name and size (0 elsewhere).</summary>
    public int DuplicateCount { get; init; }

    public bool IsDuplicate => DuplicateCount > 1;

    public string DuplicateNote => DuplicateCount > 1 ? Loc.F("{0} copies with the same name and size", DuplicateCount) : string.Empty;

    public SearchResult WithDuplicateCount(int copies) => new()
    {
        Id = Id,
        Name = Name,
        FullPath = FullPath,
        ParentPath = ParentPath,
        RootId = RootId,
        RootName = RootName,
        IsDirectory = IsDirectory,
        Extension = Extension,
        Size = Size,
        ModifiedUtc = ModifiedUtc,
        Score = Score,
        DuplicateCount = copies
    };

    public SearchResult WithContentSnippet(string snippet) => new()
    {
        Id = Id,
        Name = Name,
        FullPath = FullPath,
        ParentPath = ParentPath,
        RootId = RootId,
        RootName = RootName,
        IsDirectory = IsDirectory,
        Extension = Extension,
        Size = Size,
        ModifiedUtc = ModifiedUtc,
        Score = Score,
        ContentSnippet = string.IsNullOrWhiteSpace(snippet) ? "…" : snippet.Trim()
    };

    public string IconGlyph => IsDirectory ? "\uE8B7" : GetFileIconGlyph(Extension);

    public string IconColorHex => IsDirectory
        ? "#FFCA28"
        : (Extension?.ToLowerInvariant()) switch
        {
            ".pdf" => "#F44336",
            ".dwg" or ".dxf" or ".step" or ".stp" => "#29B6F6",
            ".xls" or ".xlsx" or ".csv" => "#66BB6A",
            ".doc" or ".docx" => "#42A5F5",
            ".jpg" or ".jpeg" or ".png" or ".bmp" or ".webp" or ".heic" or ".heif" => "#AB47BC",
            ".mp4" or ".mov" or ".avi" or ".mkv" => "#FFA726",
            _ => "#60CDFF"
        };

    /// <summary>Type badge background: the type colour at ~18% alpha (#AARRGGBB).</summary>
    public string TypeBadgeFillHex => "#2E" + IconColorHex[1..];

    /// <summary>Type badge border: the type colour at 40% alpha (#AARRGGBB).</summary>
    public string TypeBadgeStrokeHex => "#66" + IconColorHex[1..];

    /// <summary>
    /// Spec Section 25: Do not allow long UNC paths to dominate the UI.
    /// Shows the trailing folder segments while preserving full UNC path in FullPath and tooltip.
    /// </summary>
    public string UsefulParentPath => FormatUsefulParentPath(ParentPath);

    public string TypeBadge => IsDirectory
        ? "FOLDER"
        : string.IsNullOrWhiteSpace(Extension)
            ? "FILE"
            : Extension.TrimStart('.').ToUpperInvariant();

    public string FormattedMetadata
    {
        get
        {
            // "g" = short date + short time in the user's Windows regional format
            // (e.g. 28.10.2026 19:41 in hr-HR, 10/28/2026 7:41 PM in en-US), like Explorer.
            var datePart = ModifiedUtc?.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture) ?? string.Empty;
            if (IsDirectory || Size is null)
            {
                return datePart;
            }

            var sizePart = FormatSize(Size.Value);
            return string.IsNullOrEmpty(datePart) ? sizePart : $"{sizePart} · {datePart}";
        }
    }

    public static string FormatUsefulParentPath(string? parentPath, int maxLength = 54)
    {
        if (string.IsNullOrWhiteSpace(parentPath))
        {
            return string.Empty;
        }

        var trimmed = parentPath.Trim();
        if (trimmed.Length <= maxLength)
        {
            return trimmed;
        }

        var segments = trimmed.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length >= 3)
        {
            var tail = string.Join('\\', segments.Skip(Math.Max(0, segments.Length - 2)));
            // Keep the real root: "\\server" for a share, "C:" for a local drive.
            var root = trimmed.StartsWith(@"\\", StringComparison.Ordinal) ? $@"\\{segments[0]}" : segments[0];
            return $@"{root}\…\{tail}";
        }

        return "…" + trimmed[^Math.Min(trimmed.Length, maxLength)..];
    }

    private static string GetFileIconGlyph(string? ext)
    {
        if (string.IsNullOrWhiteSpace(ext))
        {
            return "\uE8A5";
        }

        return ext.ToLowerInvariant() switch
        {
            ".pdf" => "\uEA90",
            ".dwg" or ".dxf" or ".step" or ".stp" => "\uE81E",
            ".xls" or ".xlsx" or ".csv" => "\uE9F9",
            ".doc" or ".docx" => "\uE8A5",
            ".jpg" or ".jpeg" or ".png" or ".bmp" or ".webp" or ".heic" or ".heif" => "\uEB9F",
            ".mp4" or ".mov" or ".avi" or ".mkv" => "\uE714",
            _ => "\uE8A5"
        };
    }

    public static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:0.#} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:0.#} MB";
        double gb = mb / 1024.0;
        return $"{gb:0.##} GB";
    }
}
