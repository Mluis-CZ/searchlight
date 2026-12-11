using System.IO.Compression;
using System.Text;
using System.Xml;
using UglyToad.PdfPig;

namespace Searchlight.Core.Content;

/// <summary>Why a file has no indexed text (stored so a failure is not retried until the file changes).</summary>
public enum ContentStatus
{
    Indexed = 0,
    NoText = 1,
    Failed = 2,
    TooLarge = 3
}

public sealed record ExtractedContent(ContentStatus Status, string Text)
{
    public static ExtractedContent Empty(ContentStatus status) => new(status, string.Empty);
}

/// <summary>
/// Pulls plain text out of PDF (PdfPig) and Office Open XML files (docx/xlsx/pptx, read as zip + XML),
/// plus plain-text files. Legacy binary Office formats (.doc/.xls/.ppt) are not supported.
/// Runs only in background content indexing, never during a search.
/// </summary>
public static class ContentTextExtractor
{
    /// <summary>Most text kept per file; enough for search, bounds the index size.</summary>
    public const int MaxChars = 200_000;
    public const int MaxPdfPages = 300;
    public const long MaxPdfBytes = 60L * 1024 * 1024;
    public const long MaxOfficeBytes = 40L * 1024 * 1024;
    public const long MaxPlainBytes = 4L * 1024 * 1024;

    private static readonly HashSet<string> PlainText = new(StringComparer.OrdinalIgnoreCase) { ".txt", ".csv", ".md", ".log" };
    private static readonly HashSet<string> Word = new(StringComparer.OrdinalIgnoreCase) { ".docx", ".docm" };
    private static readonly HashSet<string> Excel = new(StringComparer.OrdinalIgnoreCase) { ".xlsx", ".xlsm" };
    private static readonly HashSet<string> PowerPoint = new(StringComparer.OrdinalIgnoreCase) { ".pptx", ".pptm" };

    /// <summary>Extensions (with dot, lowercase) whose text can be indexed.</summary>
    public static IReadOnlyList<string> SupportedExtensions { get; } =
        [".pdf", ".docx", ".docm", ".xlsx", ".xlsm", ".pptx", ".pptm", ".txt", ".csv", ".md", ".log"];

    public static bool IsSupported(string? extension) =>
        !string.IsNullOrEmpty(extension) && SupportedExtensions.Contains(extension.ToLowerInvariant());

    public static long MaxBytesFor(string extension) => extension.ToLowerInvariant() switch
    {
        ".pdf" => MaxPdfBytes,
        var e when PlainText.Contains(e) => MaxPlainBytes,
        _ => MaxOfficeBytes
    };

    /// <summary>
    /// Extracts text from a file. I/O errors (file gone, share unreachable, locked) are thrown so the
    /// caller can retry later; a file that opens but cannot be parsed returns <see cref="ContentStatus.Failed"/>.
    /// </summary>
    public static ExtractedContent Extract(string path, string extension, long? size, CancellationToken cancellationToken = default)
    {
        if (size is { } bytes && bytes > MaxBytesFor(extension))
        {
            return ExtractedContent.Empty(ContentStatus.TooLarge);
        }

        // Read the whole file first (bounded above): network I/O errors surface here, not as parse errors
        byte[] data;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920))
        {
            if (stream.Length > MaxBytesFor(extension))
            {
                return ExtractedContent.Empty(ContentStatus.TooLarge);
            }
            data = new byte[stream.Length];
            stream.ReadExactly(data);
        }

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var text = ExtractFromBytes(data, extension, cancellationToken);
            text = Normalize(text);
            return text.Length == 0 ? ExtractedContent.Empty(ContentStatus.NoText) : new ExtractedContent(ContentStatus.Indexed, text);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return ExtractedContent.Empty(ContentStatus.Failed);
        }
    }

    public static string ExtractFromBytes(byte[] data, string extension, CancellationToken cancellationToken = default)
    {
        var ext = extension.ToLowerInvariant();
        if (ext == ".pdf")
        {
            return ExtractPdf(data, cancellationToken);
        }
        if (PlainText.Contains(ext))
        {
            return DecodePlainText(data);
        }
        if (Word.Contains(ext))
        {
            return ExtractZipXml(data, e => e == "word/document.xml" || e.StartsWith("word/header", StringComparison.Ordinal) || e.StartsWith("word/footer", StringComparison.Ordinal),
                textElement: "t", breakElements: ["p", "br", "tab"], cancellationToken);
        }
        if (Excel.Contains(ext))
        {
            return ExtractZipXml(data, e => e == "xl/sharedStrings.xml" || (e.StartsWith("xl/worksheets/sheet", StringComparison.Ordinal) && e.EndsWith(".xml", StringComparison.Ordinal)),
                textElement: "t", breakElements: ["si", "row", "c"], cancellationToken);
        }
        if (PowerPoint.Contains(ext))
        {
            return ExtractZipXml(data, e => e.StartsWith("ppt/slides/slide", StringComparison.Ordinal) && e.EndsWith(".xml", StringComparison.Ordinal),
                textElement: "t", breakElements: ["p"], cancellationToken);
        }
        return string.Empty;
    }

    private static string ExtractPdf(byte[] data, CancellationToken cancellationToken)
    {
        var sb = new StringBuilder();
        using var document = PdfDocument.Open(data, new ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true });
        var pages = Math.Min(document.NumberOfPages, MaxPdfPages);
        for (var i = 1; i <= pages && sb.Length < MaxChars; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = document.GetPage(i);
            foreach (var word in page.GetWords())
            {
                sb.Append(word.Text).Append(' ');
            }
            sb.Append('\n');
        }
        return sb.ToString();
    }

    private static string ExtractZipXml(
        byte[] data,
        Func<string, bool> includeEntry,
        string textElement,
        string[] breakElements,
        CancellationToken cancellationToken)
    {
        var sb = new StringBuilder();
        using var zip = new ZipArchive(new MemoryStream(data), ZipArchiveMode.Read);
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true };
        foreach (var entry in zip.Entries.Where(e => includeEntry(e.FullName)).OrderBy(e => e.FullName, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var reader = XmlReader.Create(entry.Open(), settings);
            var more = reader.Read();
            while (more && sb.Length < MaxChars)
            {
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == textElement && !reader.IsEmptyElement)
                {
                    // Leaves the reader on the node after </t>, so do not Read() again here
                    sb.Append(reader.ReadElementContentAsString());
                    more = !reader.EOF;
                    continue;
                }
                if (reader.NodeType == XmlNodeType.Element && Array.IndexOf(breakElements, reader.LocalName) >= 0)
                {
                    sb.Append(' ');
                }
                more = reader.Read();
            }
            sb.Append('\n');
        }
        return sb.ToString();
    }

    private static string DecodePlainText(byte[] data)
    {
        if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(data, 3, data.Length - 3);
        }
        if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(data, 2, data.Length - 2);
        }
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(data);
        }
        catch (DecoderFallbackException)
        {
            // Czech files saved by older Windows tools are usually Windows-1250
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(1250).GetString(data);
        }
    }

    /// <summary>Collapses whitespace runs and caps the length.</summary>
    public static string Normalize(string text)
    {
        var sb = new StringBuilder(Math.Min(text.Length, MaxChars));
        var lastWasSpace = true;
        foreach (var c in text)
        {
            if (sb.Length >= MaxChars)
            {
                break;
            }
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                if (!lastWasSpace)
                {
                    sb.Append(' ');
                    lastWasSpace = true;
                }
                continue;
            }
            sb.Append(c);
            lastWasSpace = false;
        }
        return sb.ToString().TrimEnd();
    }
}
