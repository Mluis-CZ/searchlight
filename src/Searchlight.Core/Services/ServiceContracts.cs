using Searchlight.Core.Models;

namespace Searchlight.Core.Services;

/// <summary>
/// Parsed exclusion rule for one search root: normalized ".ext" extensions and
/// filename prefixes. Files matching either are excluded from search results.
/// </summary>
public sealed record SearchExclusionRule(
    IReadOnlyList<string> Extensions,
    IReadOnlyList<string> Prefixes);

public interface ISearchRepository
{
    Task<IReadOnlyList<SearchResult>> SearchAsync(
        string query,
        IReadOnlyList<long> rootIds,
        int limit = 50,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SearchResult>> SearchAsync(
        string query,
        IReadOnlyList<long> rootIds,
        int limit,
        SearchFileTypeFilter fileTypeFilter,
        CancellationToken cancellationToken = default)
        => SearchAsync(query, rootIds, limit, cancellationToken);

    /// <summary>
    /// Search with exclusions pushed into SQL — LIMIT applies to valid results
    /// only, so excluded extensions/prefixes can't silently eat the result set.
    /// </summary>
    Task<IReadOnlyList<SearchResult>> SearchAsync(
        string query,
        IReadOnlyList<long> rootIds,
        int limit,
        SearchFileTypeFilter fileTypeFilter,
        IReadOnlyList<string>? globalExcludedExtensions,
        IReadOnlyList<string>? globalExcludedPrefixes,
        IReadOnlyDictionary<long, SearchExclusionRule>? perRootExclusions,
        CancellationToken cancellationToken = default)
        => SearchAsync(query, rootIds, limit, fileTypeFilter, cancellationToken);

    /// <summary>Paged variant: LIMIT limit+1 OFFSET offset — has-more probe included.</summary>
    Task<SearchPage> SearchPageAsync(
        string query,
        IReadOnlyList<long> rootIds,
        int limit,
        int offset,
        SearchFileTypeFilter fileTypeFilter,
        IReadOnlyList<string>? globalExcludedExtensions,
        IReadOnlyList<string>? globalExcludedPrefixes,
        IReadOnlyDictionary<long, SearchExclusionRule>? perRootExclusions,
        CancellationToken cancellationToken = default)
        => SearchPageAsync(query, rootIds, limit, offset, fileTypeFilter, globalExcludedExtensions,
            globalExcludedPrefixes, perRootExclusions, SearchRefinement.Default, cancellationToken);

    /// <summary>Paged search with sort order + date-modified filter.</summary>
    Task<SearchPage> SearchPageAsync(
        string query,
        IReadOnlyList<long> rootIds,
        int limit,
        int offset,
        SearchFileTypeFilter fileTypeFilter,
        IReadOnlyList<string>? globalExcludedExtensions,
        IReadOnlyList<string>? globalExcludedPrefixes,
        IReadOnlyDictionary<long, SearchExclusionRule>? perRootExclusions,
        SearchRefinement refinement,
        CancellationToken cancellationToken = default);

    /// <summary>A browse view (newest changes, duplicates) in scope, optionally narrowed by a name part.</summary>
    Task<SearchPage> BrowsePageAsync(
        SearchView view,
        string nameFilter,
        IReadOnlyList<long> rootIds,
        int limit,
        int offset,
        SearchFileTypeFilter fileTypeFilter,
        IReadOnlyList<string>? globalExcludedExtensions,
        IReadOnlyList<string>? globalExcludedPrefixes,
        IReadOnlyDictionary<long, SearchExclusionRule>? perRootExclusions,
        SearchRefinement refinement,
        CancellationToken cancellationToken = default)
        => Task.FromResult(new SearchPage([], false));

    /// <summary>Files whose indexed TEXT matches the query, each with a snippet (empty when none indexed).</summary>
    Task<SearchPage> SearchContentPageAsync(
        string query,
        IReadOnlyList<long> rootIds,
        int limit,
        int offset,
        SearchFileTypeFilter fileTypeFilter,
        IReadOnlyList<string>? globalExcludedExtensions,
        IReadOnlyList<string>? globalExcludedPrefixes,
        IReadOnlyDictionary<long, SearchExclusionRule>? perRootExclusions,
        SearchRefinement refinement,
        CancellationToken cancellationToken = default)
        => Task.FromResult(new SearchPage([], false));

    /// <summary>Autocomplete: names starting with prefix (case/diacritics-insensitive) in the roots.</summary>
    Task<IReadOnlyList<(string Name, DateTime? ModifiedUtc)>> FindNamesByPrefixAsync(
        string prefix, IReadOnlyList<long> rootIds, int limit, IReadOnlyList<string>? extensions = null,
        CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<(string Name, DateTime? ModifiedUtc)>>([]);

    /// <summary>Autocomplete for ext: — extensions without the dot, most common first.</summary>
    Task<IReadOnlyList<string>> GetExtensionCountsAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<string>>([]);
}

public interface ISearchService
{
    int ResultLimit { get; set; }
    SearchFileTypeFilter FileTypeFilter { get; set; }
    SearchRefinement Refinement { get => SearchRefinement.Default; set { } }

    /// <summary>Add files whose text matches after the name results (needs text indexing on a location).</summary>
    bool SearchFileContents { get => false; set { } }

    /// <summary>The <c>in:</c> name the last search could not match to a location (null when none).</summary>
    string? LastUnknownLocation => null;

    /// <summary>Autocomplete: the best indexed name starting with prefix in the scope (null = enabled roots).</summary>
    Task<string?> SuggestNameAsync(string prefix, long? scopeRootId, CancellationToken cancellationToken = default)
        => Task.FromResult<string?>(null);

    /// <summary>As above within these roots (null = enabled roots), only these extensions (".dwg"; null = any).</summary>
    Task<string?> SuggestNameAsync(
        string prefix, IReadOnlyList<long>? rootIds, IReadOnlyList<string>? extensions, CancellationToken cancellationToken = default)
        => SuggestNameAsync(prefix, rootIds is { Count: 1 } ? rootIds[0] : null, cancellationToken);

    /// <summary>Autocomplete for ext: — known extensions without the dot, most common first (cached).</summary>
    Task<IReadOnlyList<string>> GetKnownExtensionsAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<string>>([]);
    string GlobalExcludedExtensions { get; set; }
    string GlobalExcludedPrefixes { get; set; }

    Task<IReadOnlyList<SearchResult>> SearchAsync(
        string query,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SearchResult>> SearchAsync(
        string query,
        long rootId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SearchResult>> SearchAsync(
        string query,
        IReadOnlyList<long> enabledRootIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Paged search: fetches one page (ResultLimit) starting at offset and reports
    /// whether more matching rows exist beyond it. enabledRootIds null = all enabled.
    /// </summary>
    Task<SearchPage> SearchPageAsync(
        string query,
        IReadOnlyList<long>? enabledRootIds,
        int offset,
        CancellationToken cancellationToken = default);
}

/// <summary>One page of search results plus a has-more probe flag.</summary>
public sealed record SearchPage(IReadOnlyList<SearchResult> Items, bool HasMore);

public interface ISearchRootService
{
    event EventHandler? RootsChanged;

    Task<IReadOnlyList<SearchRoot>> GetAllRootsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SearchRoot>> GetEnabledRootsAsync(CancellationToken cancellationToken = default);
    Task<SearchRoot> AddRootAsync(string name, string uncPath, CancellationToken cancellationToken = default);
    Task<SearchRoot> AddRootAsync(string name, string uncPath, string excludedExtensions, string excludedPrefixes, CancellationToken cancellationToken = default);
    Task UpdateRootAsync(long rootId, string name, string uncPath, CancellationToken cancellationToken = default);
    Task UpdateRootAsync(long rootId, string name, string uncPath, string excludedExtensions, string excludedPrefixes, CancellationToken cancellationToken = default);
    Task SetRootEnabledAsync(long rootId, bool enabled, CancellationToken cancellationToken = default);
    Task UpdateRootStatusAsync(long rootId, SearchRootStatus status, string? errorMessage = null, DateTime? lastScanUtc = null, DateTime? lastSyncUtc = null, CancellationToken cancellationToken = default);
    Task<(bool IsAccessible, string? ErrorMessage)> TestRootAccessibilityAsync(long rootId, CancellationToken cancellationToken = default);
    Task RemoveRootAsync(long rootId, CancellationToken cancellationToken = default);
}

public sealed record IndexedFileMetadata(
    string FullPath,
    bool IsDirectory,
    long? Size,
    DateTime? ModifiedUtc);

public enum FileChangeKind
{
    Created,
    Changed,
    Deleted,
    Renamed
}

public sealed record FileChangeEvent(
    long RootId,
    FileChangeKind Kind,
    string FullPath,
    string? OldFullPath = null);

public interface ISQLiteIndexRepository
{
    string DatabasePath { get; }
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SearchRoot>> GetRootsAsync(CancellationToken cancellationToken = default);
    Task<SearchRoot?> GetRootByIdAsync(long rootId, CancellationToken cancellationToken = default);
    Task<SearchRoot> InsertRootAsync(SearchRoot root, CancellationToken cancellationToken = default);
    Task UpdateRootAsync(long rootId, string name, string path, CancellationToken cancellationToken = default);
    Task UpdateRootAsync(long rootId, string name, string path, string excludedExtensions, string excludedPrefixes, CancellationToken cancellationToken = default);
    Task SetRootEnabledAsync(long rootId, bool enabled, CancellationToken cancellationToken = default);
    Task UpdateRootStatusAsync(long rootId, SearchRootStatus status, string? errorMessage = null, DateTime? lastScanUtc = null, DateTime? lastSyncUtc = null, CancellationToken cancellationToken = default);
    Task DeleteRootAndIndexAsync(long rootId, CancellationToken cancellationToken = default);
    /// <summary>Mutable on purpose: sync removes each seen path, so leftovers = deleted files.</summary>
    Task<Dictionary<string, IndexedFileMetadata>> GetRootMetadataMapAsync(long rootId, CancellationToken cancellationToken = default);
    Task UpsertBatchAsync(IReadOnlyList<FileIndexEntry> entries, CancellationToken cancellationToken = default);
    Task DeleteByFullPathsAsync(IReadOnlyList<string> fullPaths, CancellationToken cancellationToken = default);
    /// <summary>Deletes the path itself and every indexed item beneath it.</summary>
    Task DeleteSubtreeAsync(string fullPath, CancellationToken cancellationToken = default);
    Task DeleteByRootIdAsync(long rootId, CancellationToken cancellationToken = default);
    /// <summary>Drops FTS triggers + secondary indexes for bulk rebuild. Pair with EndBulkIndexLoadAsync.</summary>
    Task BeginBulkIndexLoadAsync(CancellationToken cancellationToken = default);
    /// <summary>Recreates indexes + triggers and bulk-rebuilds FTS after a BeginBulkIndexLoadAsync load.</summary>
    Task EndBulkIndexLoadAsync(CancellationToken cancellationToken = default);
    Task<long> GetIndexedItemCountAsync(long? rootId = null, CancellationToken cancellationToken = default);
    Task<(long TotalIndexedItems, double DatabaseSizeMegabytes)> OptimizeIndexAsync(CancellationToken cancellationToken = default);

    // Text inside files (background content indexing; never used by a search)
    Task<IReadOnlyList<Searchlight.Core.Content.ContentWorkItem>> GetPendingContentAsync(long rootId, IReadOnlyList<string> extensions, int limit, CancellationToken cancellationToken = default);
    Task SaveContentBatchAsync(IReadOnlyList<Searchlight.Core.Content.ContentRecord> records, CancellationToken cancellationToken = default);
    Task<int> PurgeOrphanContentAsync(CancellationToken cancellationToken = default);
    Task DeleteRootContentAsync(long rootId, CancellationToken cancellationToken = default);
    Task<long> GetIndexedContentCountAsync(CancellationToken cancellationToken = default);
    Task SetRootIndexContentAsync(long rootId, bool indexContent, CancellationToken cancellationToken = default);
}

public interface IFileScanner
{
    IAsyncEnumerable<FileIndexEntry> EnumerateRootAsync(SearchRoot root, CancellationToken cancellationToken = default);
}

public interface IFileWatcherManager : IDisposable
{
    event EventHandler<FileChangeEvent>? FileChanged;

    void StartWatching(SearchRoot root);
    void StopWatching(long rootId);
    Task RefreshWatchersForEnabledRootsAsync(CancellationToken cancellationToken = default);
}

public sealed record IndexingProgressEventArgs(
    long RootId,
    string RootName,
    long ProcessedItems,
    SearchRootStatus Status,
    double ElapsedMilliseconds,
    string? ErrorMessage = null,
    long Sequence = 0);

public interface IIndexingCoordinator : IDisposable
{
    event EventHandler<IndexingProgressEventArgs>? IndexingProgressChanged;

    void EnqueueChange(FileChangeEvent changeEvent);
    void StartPeriodicSync(TimeSpan? interval = null);
    void StopPeriodicSync();

    Task StartInitialScanAsync(long rootId, CancellationToken cancellationToken = default);
    Task SynchronizeRootAsync(long rootId, CancellationToken cancellationToken = default);
    Task SynchronizeAllEnabledRootsAsync(CancellationToken cancellationToken = default);
    Task RebuildRootIndexAsync(long rootId, CancellationToken cancellationToken = default);
    /// <summary>
    /// A result the user tried to open is gone: drop it (and its subtree) from the index and
    /// re-read its parent folder (shallow) so an in-place rename appears immediately.
    /// Moves to other folders are picked up by the next incremental sync.
    /// </summary>
    Task ReconcileStaleItemAsync(long rootId, string fullPath, CancellationToken cancellationToken = default);
}

public interface IExplorerService
{
    bool OpenResult(SearchResult result);
    bool RevealInExplorer(SearchResult result);
    bool OpenWithDefaultAssociation(SearchResult result);
    bool ShowProperties(SearchResult result);
}

public interface IGlobalHotkeyService : IDisposable
{
    event EventHandler? HotkeyPressed;
    bool Register(nint windowHandle);
    bool UpdateHotkey(uint modifiers, uint virtualKey);
    void Unregister();
}

public interface IUserSettingsService
{
    UserSettings Current { get; }
    void Load();
    void Save();
}

public interface ISingleInstanceService : IDisposable
{
    event EventHandler? SecondInstanceActivated;
    bool TryAcquirePrimaryInstance();
    Task NotifyPrimaryInstanceAsync(CancellationToken cancellationToken = default);
}
