using System.Diagnostics;
using Searchlight.Core.Models;
using Searchlight.Core.Search;

namespace Searchlight.Core.Services;

/// <summary>
/// Local FTS5 search service. Never enumerates or inspects network shares during search.
/// Applies SQL-level root & file-type filtering plus global and per-root extension/prefix exclusions.
/// </summary>
public sealed class SearchService : ISearchService
{
    public const int DefaultResultLimit = 50;

    private readonly ISearchRepository _searchRepository;
    private readonly ISearchRootService _searchRootService;

    // Short-TTL roots cache — a burst of keystrokes shares one DB read instead of
    // two round-trips per query. 300ms staleness is far below human reaction time,
    // so enable/disable toggles always converge on the very next search.

    public int ResultLimit { get; set; }
    public SearchFileTypeFilter FileTypeFilter { get; set; } = SearchFileTypeFilter.All;
    public SearchRefinement Refinement { get; set; } = SearchRefinement.Default;
    public bool SearchFileContents { get; set; } = true;

    /// <summary>Text hits added after the last page of name hits (kept small: names stay first).</summary>
    public const int ContentHitsAfterNames = 25;
    /// <summary>Shortest query that also looks inside files (one or two letters match nearly every text).</summary>
    public const int MinContentQueryLength = 3;
    public string GlobalExcludedExtensions { get; set; } = string.Empty;
    public string GlobalExcludedPrefixes { get; set; } = string.Empty;

    /// <summary>The <c>in:</c> name the last search couldn't match to a location (null when none).</summary>
    public string? LastUnknownLocation { get; private set; }

    public SearchService(
        ISearchRepository searchRepository,
        ISearchRootService searchRootService,
        int resultLimit = DefaultResultLimit)
    {
        ArgumentNullException.ThrowIfNull(searchRepository);
        ArgumentNullException.ThrowIfNull(searchRootService);

        _searchRepository = searchRepository;
        _searchRootService = searchRootService;
        ResultLimit = Math.Max(1, resultLimit);
        _searchRootService.RootsChanged += (_, _) => _roots = null;
    }

    public async Task<IReadOnlyList<SearchResult>> SearchAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        // Live read — the enabled set is correctness-critical (toggle then search
        // immediately must converge). One GetAllRootsAsync round-trip replaces the
        // old GetEnabledRootsAsync + GetAllRootsAsync pair; exclusion metadata is
        // read from the same fresh list.
        var roots = await _searchRootService.GetAllRootsAsync(cancellationToken).ConfigureAwait(false);
        var enabledRoots = roots.Where(r => r.Enabled).ToList();
        if (enabledRoots.Count == 0)
        {
            return [];
        }

        var enabledRootIds = enabledRoots.Select(r => r.Id).ToList();
        return (await SearchWithRootsAsync(query, enabledRootIds, enabledRoots, 0, cancellationToken).ConfigureAwait(false)).Items;
    }

    public const int NameSuggestionCandidates = 50;
    private static readonly TimeSpan KnownExtensionsTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RootsTtl = TimeSpan.FromSeconds(30);
    private volatile IReadOnlyList<SearchRoot>? _roots;
    private DateTime _rootsUtc;
    private IReadOnlyList<string>? _knownExtensions;
    private DateTime _knownExtensionsUtc;

    public Task<string?> SuggestNameAsync(string prefix, long? scopeRootId, CancellationToken cancellationToken = default)
        => SuggestNameAsync(prefix, scopeRootId is { } id ? [id] : null, null, cancellationToken);

    public async Task<string?> SuggestNameAsync(
        string prefix,
        IReadOnlyList<long>? rootIds,
        IReadOnlyList<string>? extensions,
        CancellationToken cancellationToken = default)
    {
        var roots = await GetRootsCachedAsync(cancellationToken).ConfigureAwait(false);
        rootIds ??= roots.Where(r => r.Enabled).Select(r => r.Id).ToList();
        if (rootIds.Count == 0)
        {
            return null;
        }
        var hits = await _searchRepository.FindNamesByPrefixAsync(prefix, rootIds, NameSuggestionCandidates, extensions, cancellationToken)
            .ConfigureAwait(false);
        return hits
            .Where(h => h.Name.Length > prefix.Length)
            .OrderBy(h => h.Name.Length)
            .ThenByDescending(h => h.ModifiedUtc ?? DateTime.MinValue)
            .ThenBy(h => h.Name, StringComparer.OrdinalIgnoreCase)
            .Select(h => h.Name)
            .FirstOrDefault();
    }

    public async Task<IReadOnlyList<string>> GetKnownExtensionsAsync(CancellationToken cancellationToken = default)
    {
        if (_knownExtensions is null || DateTime.UtcNow - _knownExtensionsUtc > KnownExtensionsTtl)
        {
            _knownExtensions = await _searchRepository.GetExtensionCountsAsync(cancellationToken).ConfigureAwait(false);
            _knownExtensionsUtc = DateTime.UtcNow;
        }
        return _knownExtensions;
    }

    private async Task<IReadOnlyList<SearchRoot>> GetRootsCachedAsync(CancellationToken cancellationToken)
    {
        // Roots cached until RootsChanged (an enable/disable toggle or edit applies at once): the
        // live read costs 25-30 ms per search, 40-140 ms while indexing holds the database.
        var roots = _roots;
        if (roots is null || DateTime.UtcNow - _rootsUtc > RootsTtl)
        {
            roots = await _searchRootService.GetAllRootsAsync(cancellationToken).ConfigureAwait(false);
            _roots = roots;
            _rootsUtc = DateTime.UtcNow;
        }
        return roots;
    }

    public Task<IReadOnlyList<SearchResult>> SearchAsync(
        string query,
        long rootId,
        CancellationToken cancellationToken = default)
    {
        return SearchAsync(query, [rootId], cancellationToken);
    }

    public async Task<IReadOnlyList<SearchResult>> SearchAsync(
        string query,
        IReadOnlyList<long> enabledRootIds,
        CancellationToken cancellationToken = default)
    {
        if (enabledRootIds is null || enabledRootIds.Count == 0)
        {
            return [];
        }

        var allRoots = await GetRootsCachedAsync(cancellationToken).ConfigureAwait(false);
        return (await SearchWithRootsAsync(query, enabledRootIds, allRoots, 0, cancellationToken).ConfigureAwait(false)).Items;
    }

    public async Task<SearchPage> SearchPageAsync(
        string query,
        IReadOnlyList<long>? enabledRootIds,
        int offset,
        CancellationToken cancellationToken = default)
    {
        if (enabledRootIds is null)
        {
            var roots = await GetRootsCachedAsync(cancellationToken).ConfigureAwait(false);
            var enabledRoots = roots.Where(r => r.Enabled).ToList();
            if (enabledRoots.Count == 0)
            {
                return new SearchPage([], false);
            }
            return await SearchWithRootsAsync(
                query, enabledRoots.Select(r => r.Id).ToList(), enabledRoots, offset, cancellationToken).ConfigureAwait(false);
        }

        if (enabledRootIds.Count == 0)
        {
            return new SearchPage([], false);
        }

        var allRoots = await GetRootsCachedAsync(cancellationToken).ConfigureAwait(false);
        return await SearchWithRootsAsync(query, enabledRootIds, allRoots, offset, cancellationToken).ConfigureAwait(false);
    }

    private async Task<SearchPage> SearchWithRootsAsync(
        string query,
        IReadOnlyList<long> rootIds,
        IReadOnlyList<SearchRoot> rootsMetadata,
        int offset,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        LastUnknownLocation = null;

        // ext:/in: filters typed in the query. in: overrides the scope (any configured root).
        var parsed = SearchQuery.Parse(query);
        var refinement = Refinement;
        if (parsed.HasKeywords) // also a keyword still without its value: never searched as text
        {
            if (parsed.Text.Length == 0 && parsed.View == SearchView.Normal)
            {
                if (!parsed.HasFilters || parsed.ContentOnly)
                {
                    return new SearchPage([], false); // "size:" still being typed
                }
                // Only filters ("ext:glb size:>10MB"): list what matches, newest changes first
                parsed = parsed with { View = SearchView.RecentlyChanged };
            }
            query = parsed.Text;
            if (parsed.Extensions.Count > 0)
            {
                refinement = refinement with { Extensions = parsed.Extensions };
            }
            if (parsed.MinSize is not null || parsed.MaxSize is not null)
            {
                refinement = refinement with { MinSize = parsed.MinSize, MaxSize = parsed.MaxSize };
            }
            if (parsed.Modified is { } modified)
            {
                refinement = refinement with { Modified = modified }; // typed modified: wins over the dropdown
            }
            if (parsed.Locations.Count > 0)
            {
                var allRoots = await GetRootsCachedAsync(cancellationToken).ConfigureAwait(false);
                var located = SearchQuery.ResolveLocations(parsed.Locations, allRoots)!;
                if (located.Count == 0)
                {
                    LastUnknownLocation = SearchQuery.FirstUnknownLocation(parsed.Locations, allRoots);
                    return new SearchPage([], false);
                }
                rootIds = located;
                rootsMetadata = allRoots;
            }
        }

        // Exclusions are pushed into SQL — LIMIT applies to valid results only, so
        // excluded hits can no longer silently eat the candidate window (the old
        // fetch-500-then-filter approach dropped real matches on large indexes).
        var globalExts = SearchRoot.ParseExtensionList(GlobalExcludedExtensions);
        var globalPrefixes = SearchRoot.ParsePrefixList(GlobalExcludedPrefixes);
        var rootsById = rootsMetadata.ToDictionary(r => r.Id);

        Dictionary<long, SearchExclusionRule>? perRoot = null;
        foreach (var id in rootIds)
        {
            if (rootsById.TryGetValue(id, out var root))
            {
                var exts = root.GetNormalizedExcludedExtensions();
                var prefixes = root.GetNormalizedExcludedPrefixes();
                if (exts.Count > 0 || prefixes.Count > 0)
                {
                    perRoot ??= new Dictionary<long, SearchExclusionRule>();
                    perRoot[id] = new SearchExclusionRule(exts.ToList(), prefixes);
                }
            }
        }

        var globalExtsOrNull = globalExts.Count > 0 ? globalExts.ToList() : null;
        var prefixesOrNull = globalPrefixes.Count > 0 ? globalPrefixes : null;

        // changed: / dupes: — browse views over the scope; the text only narrows names
        if (parsed.View != SearchView.Normal)
        {
            var browsePage = await _searchRepository.BrowsePageAsync(
                parsed.View, query, rootIds, ResultLimit, offset, FileTypeFilter, globalExtsOrNull, prefixesOrNull, perRoot, refinement, cancellationToken).ConfigureAwait(false);
            Trace.WriteLine($"[SearchPerf] {parsed.View} '{query}' -> {browsePage.Items.Count} rows in {sw.Elapsed.TotalMilliseconds:0.0} ms");
            return browsePage;
        }

        // text: — only what is inside files, paged like a normal search
        if (parsed.ContentOnly)
        {
            var contentPage = await _searchRepository.SearchContentPageAsync(
                query, rootIds, ResultLimit, offset, FileTypeFilter, globalExtsOrNull, prefixesOrNull, perRoot, refinement, cancellationToken).ConfigureAwait(false);
            Trace.WriteLine($"[Search] text:'{query}' -> {contentPage.Items.Count} results in {sw.Elapsed.TotalMilliseconds:0.0} ms");
            return contentPage;
        }

        var page = await _searchRepository.SearchPageAsync(
            query,
            rootIds,
            ResultLimit,
            offset,
            FileTypeFilter,
            globalExtsOrNull,
            prefixesOrNull,
            perRoot,
            refinement,
            cancellationToken).ConfigureAwait(false);

        // After the LAST page of name hits, add files that match by their text (names always come first,
        // so paging through names is unchanged). Already-listed files are not repeated.
        if (SearchFileContents && !page.HasMore && query.Trim().Length >= MinContentQueryLength)
        {
            var contentPage = await _searchRepository.SearchContentPageAsync(
                query, rootIds, ContentHitsAfterNames + page.Items.Count, 0, FileTypeFilter, globalExtsOrNull, prefixesOrNull, perRoot, refinement, cancellationToken).ConfigureAwait(false);
            if (contentPage.Items.Count > 0)
            {
                var listed = new HashSet<long>(page.Items.Select(i => i.Id));
                var merged = page.Items.ToList();
                merged.AddRange(contentPage.Items.Where(i => listed.Add(i.Id)).Take(ContentHitsAfterNames));
                page = new SearchPage(merged, false);
            }
        }

        sw.Stop();
        Trace.WriteLine($"[Search] '{query}' -> {page.Items.Count} results (hasMore={page.HasMore}) in {sw.Elapsed.TotalMilliseconds:0.0} ms");

        return page;
    }
}
