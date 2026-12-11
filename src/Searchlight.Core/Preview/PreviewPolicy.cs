using System.Collections.Frozen;

namespace Searchlight.Core.Preview;

/// <summary>
/// Decides how a file is previewed (by extension only — never touches the file) and when
/// a big file needs the user's "Load anyway?" before the preview reads it.
/// </summary>
public static class PreviewPolicy
{
    /// <summary>Text previews read at most this many bytes from the start of the file.</summary>
    public const long TextPreviewBytes = 2L * 1024 * 1024;

    /// <summary>STEP/IGES above this size ask first (parsing is CPU and memory heavy).</summary>
    public const long StepConfirmBytes = 50L * 1024 * 1024;

    /// <summary>Other 3D and 2D CAD files above this size ask first.</summary>
    public const long CadConfirmBytes = 150L * 1024 * 1024;

    private static readonly FrozenDictionary<string, PreviewKind> KindByExtension = Build();

    private static readonly FrozenSet<string> StepLikeExtensions =
        new[] { ".step", ".stp", ".iges", ".igs" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static PreviewKind KindFor(string? extension, bool isDirectory)
    {
        if (isDirectory || string.IsNullOrWhiteSpace(extension))
        {
            return PreviewKind.None;
        }

        var normalized = extension.StartsWith('.') ? extension : "." + extension;
        return KindByExtension.TryGetValue(normalized, out var kind) ? kind : PreviewKind.None;
    }

    private static readonly FrozenSet<string> DocxExtensions =
        new[] { ".docx", ".docm" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> SheetExtensions =
        new[] { ".xlsx", ".xlsm", ".xlsb", ".xls" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ParasolidExtensions =
        new[] { ".x_t", ".x_b", ".xmt_txt", ".xmt_bin" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The viewer's own converter for an Office file when no Windows preview handler can show it:
    /// "docx" (mammoth), "sheet" (SheetJS) or null (nothing offline can render it).
    /// </summary>
    public static string? OfficeWebFallback(string? extension)
    {
        var normalized = Normalize(extension);
        return DocxExtensions.Contains(normalized) ? "docx" : SheetExtensions.Contains(normalized) ? "sheet" : null;
    }

    /// <summary>Parasolid transmit files: no free reader exists, so the window explains instead of failing.</summary>
    public static bool IsParasolid(string? extension) => ParasolidExtensions.Contains(Normalize(extension));

    private static string Normalize(string? extension) =>
        string.IsNullOrEmpty(extension) ? string.Empty : extension.StartsWith('.') ? extension : "." + extension;

    public static bool NeedsLoadConfirmation(PreviewKind kind, string? extension, long? sizeBytes)
    {
        if (sizeBytes is not { } size || kind is not (PreviewKind.Model3D or PreviewKind.Cad2D))
        {
            return false;
        }

        var normalized = extension is null ? string.Empty : extension.StartsWith('.') ? extension : "." + extension;
        var limit = StepLikeExtensions.Contains(normalized) ? StepConfirmBytes : CadConfirmBytes;
        return size > limit;
    }

    private static FrozenDictionary<string, PreviewKind> Build()
    {
        var map = new Dictionary<string, PreviewKind>(StringComparer.OrdinalIgnoreCase);
        void Add(PreviewKind kind, params string[] extensions)
        {
            foreach (var ext in extensions)
            {
                map[ext] = kind;
            }
        }

        Add(PreviewKind.Model3D, ".stl", ".obj", ".gltf", ".glb", ".3mf", ".ply", ".fbx", ".step", ".stp", ".iges", ".igs");
        Add(PreviewKind.Cad2D, ".dwg", ".dxf");
        Add(PreviewKind.Pdf, ".pdf");
        Add(PreviewKind.Image, ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff", ".webp", ".svg", ".heic");
        Add(PreviewKind.Video, ".mp4", ".webm", ".mov", ".m4v");
        Add(PreviewKind.Audio, ".mp3", ".wav", ".m4a", ".ogg", ".flac");
        Add(PreviewKind.Text, ".txt", ".md", ".csv", ".json", ".xml", ".log", ".cs", ".js", ".ts", ".py", ".ps1",
            ".bat", ".cmd", ".ini", ".cfg", ".yaml", ".yml", ".html", ".css", ".sql");
        Add(PreviewKind.Office, ".docx", ".docm", ".doc", ".rtf", ".xlsx", ".xlsm", ".xlsb", ".xls", ".pptx", ".pptm", ".ppt", ".msg");
        return map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }
}
