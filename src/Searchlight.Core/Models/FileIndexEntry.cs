namespace Searchlight.Core.Models;

public sealed class FileIndexEntry
{
    public long Id { get; set; }
    public long RootId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public string? ParentPath { get; set; }
    public bool IsDirectory { get; set; }
    public string? Extension { get; set; }
    public long? Size { get; set; }
    public DateTime? CreatedUtc { get; set; }
    public DateTime? ModifiedUtc { get; set; }
    public DateTime LastIndexedUtc { get; set; } = DateTime.UtcNow;
}
