namespace Searchlight.Core.Models;

/// <summary>Persisted entry of the "Recently opened" list (settings.json).</summary>
public sealed class RecentFileRecord
{
    public string FullPath { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ParentPath { get; set; } = string.Empty;
    public long RootId { get; set; }
    public string RootName { get; set; } = string.Empty;
    public bool IsDirectory { get; set; }
    public string Extension { get; set; } = string.Empty;
    public long? Size { get; set; }
    public DateTime? ModifiedUtc { get; set; }
    public DateTime OpenedUtc { get; set; }

    public static RecentFileRecord From(SearchResult r) => new()
    {
        FullPath = r.FullPath,
        Name = r.Name,
        ParentPath = r.ParentPath,
        RootId = r.RootId,
        RootName = r.RootName,
        IsDirectory = r.IsDirectory,
        Extension = r.Extension,
        Size = r.Size,
        ModifiedUtc = r.ModifiedUtc,
        OpenedUtc = DateTime.UtcNow
    };

    public SearchResult ToSearchResult() => new()
    {
        FullPath = FullPath,
        Name = Name,
        ParentPath = ParentPath,
        RootId = RootId,
        RootName = RootName,
        IsDirectory = IsDirectory,
        Extension = Extension,
        Size = Size,
        ModifiedUtc = ModifiedUtc
    };
}
