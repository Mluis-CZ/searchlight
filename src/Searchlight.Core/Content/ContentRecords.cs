namespace Searchlight.Core.Content;

/// <summary>A file whose text is missing or older than the file (from FileIndex).</summary>
public sealed record ContentWorkItem(string FullPath, string Extension, long? Size, string? ModifiedUtc);

/// <summary>The result of reading one file, written to FileContent / FileContentFts.</summary>
public sealed record ContentRecord(string FullPath, string? ModifiedUtc, long? Size, ContentStatus Status, string Text);
