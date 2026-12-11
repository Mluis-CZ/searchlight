using Searchlight.Core.Localization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Searchlight.Core.Models;

/// <summary>
/// One entry in the launcher's "Recent" searches list. IsSelected mirrors the
/// ListView selection so the row template can show the "↵ Search" hint and the
/// remove button only on the selected/hovered row (the timestamp yields its place).
/// </summary>
public sealed partial class RecentSearchEntry : ObservableObject
{
    public string Query { get; }

    /// <summary>When the query was committed (default = unknown, legacy entry).</summary>
    public DateTime RecordedUtc { get; set; } = DateTime.UtcNow;

    /// <summary>The result that was opened from this search, shown as the second line.</summary>
    public SearchResult? LastOpened { get; init; }

    public bool HasLastOpened => LastOpened is not null;
    public string LastOpenedName => LastOpened?.Name ?? string.Empty;
    public string LastOpenedLocation => LastOpened is null ? string.Empty : $"· {LastOpened.RootName}";
    public string LastOpenedGlyph => LastOpened?.IconGlyph ?? string.Empty;
    public string LastOpenedColorHex => LastOpened?.IconColorHex ?? "#9CA3AF";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTime))]
    private bool _isSelected;

    /// <summary>Pinned entries stay at the top, survive "Clear" and never fall off the size cap.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PinGlyph))]
    [NotifyPropertyChangedFor(nameof(PinTooltip))]
    [NotifyPropertyChangedFor(nameof(LeadingGlyph))]
    private bool _isPinned;

    /// <summary>Row icon: pin for pinned entries, clock for history.</summary>
    public string LeadingGlyph => IsPinned ? "\uE718" : "\uE81C";

    public string PinGlyph => IsPinned ? "\uE77A" : "\uE718"; // Unpin : Pin
    public string PinTooltip => Loc.T(IsPinned ? "Unpin" : "Pin to top");
    public static string SearchHint => Loc.T("↵ Search");
    public static string RemoveText => Loc.T("Remove");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTime))]
    private string _relativeTime = string.Empty;

    /// <summary>Timestamp is visible unless the row is selected (hint + × take its place).</summary>
    public bool ShowTime => !IsSelected && RelativeTime.Length > 0;

    public RecentSearchEntry(string query)
    {
        Query = query;
    }

    public void RefreshRelativeTime(DateTime nowUtc) => RelativeTime = RelativeTimeFormatter.Format(RecordedUtc, nowUtc);

    public override string ToString() => Query;
}
