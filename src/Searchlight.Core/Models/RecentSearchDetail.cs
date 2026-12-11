namespace Searchlight.Core.Models;

/// <summary>
/// Persisted extras for one recent search (settings.json, keyed by lower-case query):
/// when it was last used and which result was opened from it.
/// </summary>
public sealed class RecentSearchDetail
{
    public DateTime RecordedUtc { get; set; }
    public RecentFileRecord? LastOpened { get; set; }
}
