using System.ComponentModel;

namespace Searchlight.Core.Models;

public enum SearchRootStatus
{
    Pending,
    Ready,
    Scanning,
    Syncing,
    Unavailable,
    Error
}

public sealed class SearchRoot : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Re-notifies all bound properties after in-place mutation (sync progress, enable toggle).</summary>
    public void RefreshDisplay() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));

    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? LastScanUtc { get; set; }
    public DateTime? LastSuccessfulSyncUtc { get; set; }
    public SearchRootStatus Status { get; set; } = SearchRootStatus.Ready;
    public string? ErrorMessage { get; set; }
    public long IndexedItemCount { get; set; }

    /// <summary>
    /// Comma/semicolon-separated file extensions excluded for this root (e.g. ".xmp, .bak, .dwl").
    /// </summary>
    public string ExcludedExtensions { get; set; } = string.Empty;

    /// <summary>
    /// Comma/semicolon-separated filename prefixes excluded for this root (e.g. "_med_, _sml_").
    /// </summary>
    public string ExcludedPrefixes { get; set; } = string.Empty;

    /// <summary>Also index the text inside PDF / Office / text files (background, after each sync).</summary>
    public bool IndexContent { get; set; }

    /// <summary>Default for a new location: local folders yes, network shares no (every PC would download every file).</summary>
    public static bool DefaultIndexContentFor(string? path) =>
        !string.IsNullOrWhiteSpace(path) && !path.TrimStart().StartsWith(@"\\", StringComparison.Ordinal) && !path.TrimStart().StartsWith("//", StringComparison.Ordinal);

    public string StatusDisplay => Status switch
    {
        SearchRootStatus.Ready => "✓ Ready",
        SearchRootStatus.Scanning => "⟳ Scanning...",
        SearchRootStatus.Syncing => "⟳ Syncing...",
        SearchRootStatus.Unavailable => "⚠ Unavailable",
        SearchRootStatus.Error => "✕ Error",
        _ => "• Pending"
    };

    public string StatusColorHex => Status switch
    {
        SearchRootStatus.Ready => "#4ADE80",
        SearchRootStatus.Scanning or SearchRootStatus.Syncing => "#60CDFF",
        SearchRootStatus.Unavailable => "#FBBF24",
        SearchRootStatus.Error => "#F87171",
        _ => "#9CA3AF"
    };

    /// <summary>Semantic tone of <see cref="Status"/>; the UI maps it to a theme-aware brush
    /// (the hex above is tuned for dark surfaces only).</summary>
    public string StatusTone => Status switch
    {
        SearchRootStatus.Ready => UiTone.Success,
        SearchRootStatus.Scanning or SearchRootStatus.Syncing => UiTone.Info,
        SearchRootStatus.Unavailable => UiTone.Caution,
        SearchRootStatus.Error => UiTone.Critical,
        _ => UiTone.Neutral
    };

    public bool IsNetworkShare => Path.StartsWith(@"\\", StringComparison.Ordinal);

    public string LocationIconGlyph => IsNetworkShare ? "\uE8CE" : "\uE8B7";

    public string LocationIconColorHex => IsNetworkShare ? "#60CDFF" : "#FFCA28";

    public string ItemCountBadge => $"{IndexedItemCount:N0} items";

    public string SummaryLine
    {
        get
        {
            var syncPart = LastSuccessfulSyncUtc.HasValue
                ? $"Last sync {LastSuccessfulSyncUtc.Value.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture)}"
                : "Never synced";
            var exclusionsPart = BuildExclusionsSummary();
            var baseSummary = string.IsNullOrWhiteSpace(exclusionsPart)
                ? syncPart
                : $"{syncPart} · {exclusionsPart}";

            return string.IsNullOrWhiteSpace(ErrorMessage)
                ? baseSummary
                : $"{baseSummary} · {ErrorMessage}";
        }
    }

    private string BuildExclusionsSummary()
    {
        var parts = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(ExcludedExtensions))
        {
            parts.Add($"ext: {ExcludedExtensions.Trim()}");
        }
        if (!string.IsNullOrWhiteSpace(ExcludedPrefixes))
        {
            parts.Add($"prefix: {ExcludedPrefixes.Trim()}");
        }

        return parts.Count == 0 ? string.Empty : $"Excludes ({string.Join("; ", parts)})";
    }

    public HashSet<string> GetNormalizedExcludedExtensions()
        => ParseExtensionList(ExcludedExtensions);

    public IReadOnlyList<string> GetNormalizedExcludedPrefixes()
        => ParsePrefixList(ExcludedPrefixes);

    // Parsed exclusion lists, cached per raw string — ShouldExcludeFile runs for every
    // file of a scan (855k+ calls) and used to re-parse the lists each time.
    // Immutable holders swapped by reference → safe for the parallel scanner's threads.
    private sealed record ExtensionCache(string Raw, HashSet<string> Set);
    private sealed record PrefixCache(string Raw, IReadOnlyList<string> List);
    private ExtensionCache? _extCache;
    private PrefixCache? _prefixCache;

    private HashSet<string> CachedExcludedExtensions()
    {
        var cache = _extCache;
        if (cache is null || !ReferenceEquals(cache.Raw, ExcludedExtensions))
        {
            cache = new ExtensionCache(ExcludedExtensions, ParseExtensionList(ExcludedExtensions));
            _extCache = cache;
        }
        return cache.Set;
    }

    private IReadOnlyList<string> CachedExcludedPrefixes()
    {
        var cache = _prefixCache;
        if (cache is null || !ReferenceEquals(cache.Raw, ExcludedPrefixes))
        {
            cache = new PrefixCache(ExcludedPrefixes, ParsePrefixList(ExcludedPrefixes));
            _prefixCache = cache;
        }
        return cache.List;
    }

    public bool ShouldExcludeFile(string fileName)
    {
        if (string.IsNullOrEmpty(fileName))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(ExcludedExtensions))
        {
            var ext = System.IO.Path.GetExtension(fileName);
            if (!string.IsNullOrEmpty(ext) && CachedExcludedExtensions().Contains(ext))
            {
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(ExcludedPrefixes))
        {
            foreach (var prefix in CachedExcludedPrefixes())
            {
                if (fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static HashSet<string> ParseExtensionList(string? rawExtensions)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(rawExtensions))
        {
            return set;
        }

        var tokens = rawExtensions.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var token in tokens)
        {
            var cleaned = token.TrimStart('*');
            if (string.IsNullOrWhiteSpace(cleaned))
            {
                continue;
            }

            if (!cleaned.StartsWith('.'))
            {
                cleaned = "." + cleaned;
            }

            set.Add(cleaned);
        }

        return set;
    }

    public static IReadOnlyList<string> ParsePrefixList(string? rawPrefixes)
    {
        if (string.IsNullOrWhiteSpace(rawPrefixes))
        {
            return [];
        }

        return rawPrefixes
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToList();
    }

    /// <summary>
    /// A fresh install starts with no locations: the user adds their own, or an organisation
    /// ships them in company.json (see installer/company.sample.json).
    /// </summary>
    public static IReadOnlyList<SearchRoot> GetInitialDefaultRoots() => SeedRootsForTests ?? [];

    /// <summary>Lets the test project seed sample locations into fresh test databases.</summary>
    internal static IReadOnlyList<SearchRoot>? SeedRootsForTests { get; set; }
}
