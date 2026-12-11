using Searchlight.Core.Preview;

namespace Searchlight.Core.Models;

/// <summary>
/// User-facing launcher preferences persisted to %LOCALAPPDATA%\Searchlight\settings.json.
/// </summary>
public sealed class UserSettings
{
    public PresentationMode PresentationMode { get; set; } = PresentationMode.Windows11Launcher;

    /// <summary>"System" (follows Windows), "Dark" or "Light".</summary>
    public string Theme { get; set; } = "System";

    /// <summary>UI language: "System" (Windows display language), "en" or "cs". Applied at startup.</summary>
    public string Language { get; set; } = "System";

    /// <summary>Most-recent-first queries the user actually acted on (opened/revealed a result). Max 15.</summary>
    public List<string> RecentSearches { get; set; } = [];

    /// <summary>Pinned queries in pin order (shown above recent searches, never evicted).</summary>
    public List<string> PinnedSearches { get; set; } = [];

    /// <summary>Whether the empty search box shows the "Search in" / "File type" shortcut chips.</summary>
    public bool ShowQuickStart { get; set; } = true;

    /// <summary>Grey inline completion (ghost text) in the search box; Tab or → accepts it.</summary>
    public bool AutocompleteEnabled { get; set; } = true;
    /// <summary>Also list files whose text matches (for locations with text indexing on).</summary>
    public bool SearchFileContents { get; set; } = true;

    /// <summary>Side-panel sections currently open (Expander Tag values). Default: only Filters.</summary>
    public List<string> SidePanelOpenSections { get; set; } = ["Filters"];

    /// <summary>Whether the quick-start chips expander is expanded (collapsed = header row only).</summary>
    public bool QuickStartExpanded { get; set; } = true;

    /// <summary>Last company.json Version applied (managed roots/exclusions are re-applied when IT bumps it).</summary>
    public int CompanyConfigAppliedVersion { get; set; }

    /// <summary>Folder checked in the background for newer Searchlight-vX.Y.Z-Setup.exe (set by company.json or the user).</summary>
    public string? UpdateFolder { get; set; }

    /// <summary>Update version the user chose to skip ("Later" keeps asking; "Skip" silences this version).</summary>
    public string? SkippedUpdateVersion { get; set; }

    /// <summary>Last update version a Windows notification was shown for — one notification per version.</summary>
    public string? NotifiedUpdateVersion { get; set; }

    /// <summary>Per-query extras (last used time, last opened result), keyed by lower-case query.</summary>
    public Dictionary<string, RecentSearchDetail> RecentSearchDetails { get; set; } = [];

    /// <summary>Legacy on/off toggle (pre-HistoryMode). Only read to migrate older settings files.</summary>
    public bool RecentHistoryEnabled { get; set; } = true;

    /// <summary>
    /// What the empty search box shows: "Searches", "Files" or "Off". Only one history
    /// is active at a time. Null = older settings file → derived from RecentHistoryEnabled.
    /// </summary>
    public string? HistoryMode { get; set; }

    /// <summary>"List" or "Gallery" (tiles with photos and turning 3D models).</summary>
    public string ResultsView { get; set; } = "List";

    /// <summary>Most-recent-first files/folders the user opened or revealed. Max 15.</summary>
    public List<RecentFileRecord> RecentFiles { get; set; } = [];

    /// <summary>Starred files and folders, shown at the top of the empty search box (user order).</summary>
    public List<RecentFileRecord> Favorites { get; set; } = [];

    /// <summary>Bumped once the legacy junk cleanup has run, so it never re-runs.</summary>
    public int RecentHistoryCleanupVersion { get; set; }

    /// <summary>Whether the "Search in" options bar starts collapsed.</summary>
    public bool ScopeBarCollapsed { get; set; }

    /// <summary>Display name of the global hotkey preset, e.g. "Ctrl + Space".</summary>
    public string Hotkey { get; set; } = "Ctrl + Space";

    /// <summary>Whether the Windows 11-style Companion Side Panel (Filters & Performance) is open.</summary>
    public bool CompanionPanelOpen { get; set; }

    /// <summary>Maximum number of results returned per local SQLite search (50, 100, or 250).</summary>
    public int MaxResultsLimit { get; set; } = 50;

    /// <summary>Background periodic synchronization interval in minutes (15, 30, 60, or 0 for manual only).</summary>
    public int PeriodicSyncMinutes { get; set; } = 30;

    /// <summary>"CacheOnlyUnc" (default), "LiveAll", or "IconsOnly".</summary>
    public string ThumbnailMode { get; set; } = "CacheOnlyUnc";

    /// <summary>Global comma-separated extensions excluded across all locations (e.g. ".xmp, .bak, .dwl").</summary>
    public string GlobalExcludedExtensions { get; set; } = string.Empty;

    /// <summary>Global comma-separated filename prefixes excluded across all locations (e.g. "_med_, _sml_").</summary>
    public string GlobalExcludedPrefixes { get; set; } = string.Empty;

    /// <summary>Pinned: the launcher stays open (and is not always-on-top) when another window takes focus.</summary>
    public bool KeepPanelOpen { get; set; }

    /// <summary>Whether the user can freely drag the launcher panel to a custom position on any monitor.</summary>
    public bool AllowWindowFreeMove { get; set; }

    /// <summary>Persisted custom window top-left X in physical pixels (null = automatic placement).</summary>
    public int? CustomWindowX { get; set; }

    /// <summary>Persisted custom window top-left Y in physical pixels (null = automatic placement).</summary>
    public int? CustomWindowY { get; set; }

    /// <summary>Whether the panel uses a standard Windows title bar (resizable, snappable, min/max/close).</summary>
    public bool UseNativeWindowChrome { get; set; }

    /// <summary>Persisted custom window width in physical pixels (native chrome mode only).</summary>
    public int? CustomWindowWidth { get; set; }

    /// <summary>Persisted custom window height in physical pixels (native chrome mode only).</summary>
    public int? CustomWindowHeight { get; set; }

    /// <summary>Last preview window bounds in physical pixels (null = never placed → next to the launcher).</summary>
    public PixelRect? PreviewWindowBounds { get; set; }

    /// <summary>Whether the preview window follows the launcher's selected result.</summary>
    public bool PreviewFollowSelection { get; set; }
}
