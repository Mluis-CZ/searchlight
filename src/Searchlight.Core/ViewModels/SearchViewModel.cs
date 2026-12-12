using System.Collections.ObjectModel;
using System.Diagnostics;
using Searchlight.Core.Models;
using Searchlight.Core.Services;
using Searchlight.Core.Localization;
using Searchlight.Core.Search;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Searchlight.Core.ViewModels;

public sealed partial class SearchViewModel : ObservableObject
{
    private readonly ISearchService _searchService;
    private readonly ISearchRootService _rootService;
    private readonly IExplorerService _explorerService;
    private readonly Action<Action>? _uiDispatcher;
    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _loadMoreCts;
    private int _searchGeneration;
    private int _searchOffset;
    private readonly HashSet<long> _seenResultIds = new();

    public ObservableCollection<SearchResult> Results { get; } = [];
    public ObservableCollection<SearchScopeOption> ScopeOptions { get; } = [];

    [ObservableProperty]
    private string _query = string.Empty;

    [ObservableProperty]
    private SearchScopeOption _selectedScope = new(null, "All enabled locations");

    [ObservableProperty]
    private SearchResult? _selectedResult;

    [ObservableProperty]
    private PresentationMode _currentPresentationMode = PresentationMode.Windows11Launcher;

    [ObservableProperty]
    private string _statusText = Loc.T("Ready · Local SQLite Index");

    [ObservableProperty]
    private double _lastQueryDurationMs;

    [ObservableProperty]
    private bool _isSettingsOpen;

    [ObservableProperty]
    private bool _hasNoResults;

    [ObservableProperty]
    private bool _isSearching;

    [ObservableProperty]
    private bool _hasMoreResults;

    [ObservableProperty]
    private SearchFileTypeFilter _selectedFileTypeFilter = SearchFileTypeFilter.All;

    // Footer index-freshness indicator ("Up to date · synced 4 min ago" / "Photos offline …")
    [ObservableProperty]
    private string _freshnessText = string.Empty;

    [ObservableProperty]
    private string _freshnessDetails = string.Empty;

    [ObservableProperty]
    private bool _hasFreshnessWarning;

    private IReadOnlyList<SearchRoot> _lastRoots = [];

    /// <summary>Recomputes relative times ("5 min ago") — call when the launcher opens.</summary>
    public void RefreshFreshness()
    {
        // Launcher opened: refresh the ext: value list in the background (service caches it 10 min).
        _knownExtensionsLoad = null;
        _ = LoadKnownExtensionsAsync();
        var summary = IndexFreshness.Summarize(_lastRoots, DateTime.UtcNow);
        FreshnessText = summary.Text;
        FreshnessDetails = summary.Details;
        HasFreshnessWarning = summary.IsWarning;
    }

    public bool IsWindows11LauncherMode => CurrentPresentationMode == PresentationMode.Windows11Launcher;
    public bool IsRightDrawerMode => CurrentPresentationMode == PresentationMode.RightDrawer;
    public bool IsTopBarMode => CurrentPresentationMode == PresentationMode.TopBar;

    public int DebounceMilliseconds { get; set; } = 120;

    public event EventHandler? RequestCloseLauncher;
    public event EventHandler<PresentationMode>? PresentationModeChanged;

    public SearchViewModel(
        ISearchService searchService,
        ISearchRootService rootService,
        IExplorerService explorerService,
        Action<Action>? uiDispatcher = null,
        IUserSettingsService? settingsService = null)
    {
        _searchService = searchService;
        _rootService = rootService;
        _explorerService = explorerService;
        _uiDispatcher = uiDispatcher;
        _settingsService = settingsService;
        _rootService.RootsChanged += OnRootsChanged;
        _autocompleteEnabled = _settingsService?.Current.AutocompleteEnabled ?? true;
        _searchService.SearchFileContents = _settingsService?.Current.SearchFileContents ?? true;

        if (_settingsService is not null)
        {
            var settings = _settingsService.Current;
            _historyMode = Enum.TryParse<RecentHistoryMode>(settings.HistoryMode, ignoreCase: true, out var mode)
                ? mode
                : settings.RecentHistoryEnabled ? RecentHistoryMode.Searches : RecentHistoryMode.Off; // migrate old toggle

            var stored = settings.RecentSearches;
            IEnumerable<string> queries = stored.Select(q => q.Trim()).Where(q => q.Length >= 2);
            var needsSave = false;
            if (settings.RecentHistoryCleanupVersion < 1)
            {
                // One-time legacy cleanup (pre record-on-open builds stored partials like
                // "diab"): drop strict prefixes of another entry. Runs once, so a later
                // legitimate pair like "part" + "part 2" is never touched.
                queries = queries.Where(q => !stored.Any(other =>
                    other.Trim().Length > q.Length &&
                    other.Trim().StartsWith(q, StringComparison.OrdinalIgnoreCase))).ToList();
                settings.RecentHistoryCleanupVersion = 1;
                needsSave = true;
            }
            var pinned = settings.PinnedSearches.Select(q => q.Trim()).Where(q => q.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var unpinned = queries.Where(q => !pinned.Contains(q, StringComparer.OrdinalIgnoreCase)).Take(MaxRecentSearches);
            foreach (var q in pinned.Concat(unpinned))
            {
                settings.RecentSearchDetails.TryGetValue(q.ToLowerInvariant(), out var detail);
                RecentSearches.Add(new RecentSearchEntry(q)
                {
                    RecordedUtc = detail?.RecordedUtc ?? default, // legacy entries: time unknown
                    LastOpened = detail?.LastOpened?.ToSearchResult(),
                    IsPinned = pinned.Contains(q, StringComparer.OrdinalIgnoreCase)
                });
            }
            RefreshRecentTimes();
            foreach (var record in settings.RecentFiles.Take(MaxRecentFiles))
            {
                RecentFiles.Add(record.ToSearchResult());
            }
            foreach (var record in settings.Favorites.Take(MaxFavorites))
            {
                Favorites.Add(record.ToSearchResult());
            }
            if (needsSave || RecentSearches.Count(r => !r.IsPinned) != stored.Count)
            {
                PersistRecentSearches();
            }
        }
    }

    // ---- History mode: the empty box shows recent searches OR recent files, never both ----

    private RecentHistoryMode _historyMode = RecentHistoryMode.Searches;

    public RecentHistoryMode HistoryMode
    {
        get => _historyMode;
        set
        {
            if (!SetProperty(ref _historyMode, value))
            {
                return;
            }
            SelectedRecentSearch = null;
            SelectedRecentFile = null;
            OnPropertyChanged(nameof(HasRecentSearches));
            OnPropertyChanged(nameof(HasRecentFiles));
            if (_settingsService is not null)
            {
                _settingsService.Current.HistoryMode = value.ToString();
                _settingsService.Save();
            }
        }
    }

    // ---- Recently opened files (shown instead of recent searches in Files mode) ----

    public const int MaxRecentFiles = 15;

    /// <summary>Most-recent-first files/folders the user opened or revealed.</summary>
    public ObservableCollection<SearchResult> RecentFiles { get; } = [];

    [ObservableProperty]
    private SearchResult? _selectedRecentFile;

    public bool HasRecentFiles => _historyMode == RecentHistoryMode.Files && RecentFiles.Count > 0;

    /// <summary>Records an opened/revealed item. Only in Files mode — the inactive history never records.</summary>
    public void RecordRecentFile(SearchResult result)
    {
        if (_historyMode != RecentHistoryMode.Files || string.IsNullOrWhiteSpace(result.FullPath))
        {
            return;
        }
        RemoveRecentFileByPath(result.FullPath, persist: false);
        // Store a copy so the "Remove from recent" menu never matches a live search-result row
        RecentFiles.Insert(0, RecentFileRecord.From(result).ToSearchResult());
        while (RecentFiles.Count > MaxRecentFiles)
        {
            RecentFiles.RemoveAt(RecentFiles.Count - 1);
        }
        PersistRecentFiles();
    }

    public bool IsRecentFileEntry(SearchResult result) => RecentFiles.Contains(result);

    public void RemoveRecentFile(SearchResult result)
    {
        if (RecentFiles.Remove(result))
        {
            PersistRecentFiles();
        }
    }

    [RelayCommand]
    public void ClearRecentFiles()
    {
        RecentFiles.Clear();
        PersistRecentFiles();
    }

    private void RemoveRecentFileByPath(string fullPath, bool persist)
    {
        var existing = RecentFiles.FirstOrDefault(r => string.Equals(r.FullPath, fullPath, StringComparison.OrdinalIgnoreCase));
        if (existing is not null && RecentFiles.Remove(existing) && persist)
        {
            PersistRecentFiles();
        }
    }

    private void PersistRecentFiles()
    {
        OnPropertyChanged(nameof(HasRecentFiles));
        if (_settingsService is null)
        {
            return;
        }
        // Keep the original OpenedUtc for entries that weren't just re-recorded
        var previous = _settingsService.Current.RecentFiles
            .GroupBy(r => r.FullPath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().OpenedUtc, StringComparer.OrdinalIgnoreCase);
        _settingsService.Current.RecentFiles = RecentFiles.Select((r, i) =>
        {
            var record = RecentFileRecord.From(r);
            if (i > 0 && previous.TryGetValue(r.FullPath, out var opened))
            {
                record.OpenedUtc = opened;
            }
            return record;
        }).ToList();
        _settingsService.Save();
    }

    // ---- Recent search history (Windows Search-style "Recent" when the box is empty) ----

    public const int MaxRecentSearches = 15;
    private readonly IUserSettingsService? _settingsService;

    /// <summary>Most-recent-first queries the user acted on (opened/revealed a result).</summary>
    public ObservableCollection<RecentSearchEntry> RecentSearches { get; } = [];

    [ObservableProperty]
    private RecentSearchEntry? _selectedRecentSearch;

    public bool HasRecentSearches => _historyMode == RecentHistoryMode.Searches && RecentSearches.Count > 0;

    partial void OnSelectedRecentSearchChanged(RecentSearchEntry? value)
    {
        // Mirror selection into the rows so the template can show "↵ Search" + remove-x
        foreach (var entry in RecentSearches)
        {
            entry.IsSelected = ReferenceEquals(entry, value);
        }
    }

    /// <summary>
    /// Records the current query. Called on commit actions only (open / reveal), never
    /// per keystroke — so history holds "json", not "j", "js", "jso".
    /// </summary>
    public void RecordRecentSearch(SearchResult? opened = null)
    {
        var q = Query?.Trim();
        if (_historyMode != RecentHistoryMode.Searches || q is null || q.Length < 2) // "d", "hu"-style partials never reach history
        {
            return;
        }

        var now = DateTime.UtcNow;
        var entry = new RecentSearchEntry(q)
        {
            RecordedUtc = now,
            LastOpened = opened is null ? null : RecentFileRecord.From(opened).ToSearchResult()
        };
        entry.RefreshRelativeTime(now);

        var existing = RecentSearches.FirstOrDefault(r => string.Equals(r.Query, q, StringComparison.OrdinalIgnoreCase));
        if (existing is { IsPinned: true })
        {
            // Pinned: refresh its details in place — pins keep the order the user chose
            entry.IsPinned = true;
            RecentSearches[RecentSearches.IndexOf(existing)] = entry;
            PersistRecentSearches();
            return;
        }
        if (existing is not null)
        {
            RecentSearches.Remove(existing);
        }

        // Prefix-merge: if the newest unpinned entry is a strict prefix of this query and
        // was recorded within the last 10s, it was an abandoned partial — replace it.
        var firstUnpinned = PinnedCount;
        var newest = RecentSearches.ElementAtOrDefault(firstUnpinned);
        if (newest is not null &&
            q.Length > newest.Query.Length &&
            q.StartsWith(newest.Query, StringComparison.OrdinalIgnoreCase) &&
            now - newest.RecordedUtc <= TimeSpan.FromSeconds(10))
        {
            RecentSearches.RemoveAt(firstUnpinned);
        }

        RecentSearches.Insert(firstUnpinned, entry);
        while (RecentSearches.Count - PinnedCount > MaxRecentSearches)
        {
            RecentSearches.RemoveAt(RecentSearches.Count - 1);
        }
        PersistRecentSearches();
    }

    private int PinnedCount => RecentSearches.TakeWhile(r => r.IsPinned).Count();

    /// <summary>Pin moves the entry to the end of the pinned group; unpin moves it to the top of the recent group.</summary>
    public void TogglePinRecentSearch(RecentSearchEntry entry)
    {
        if (!RecentSearches.Contains(entry))
        {
            return;
        }
        RecentSearches.Remove(entry);
        entry.IsPinned = !entry.IsPinned;
        RecentSearches.Insert(PinnedCount, entry); // end of pinned group, or top of recent group
        while (RecentSearches.Count - PinnedCount > MaxRecentSearches)
        {
            RecentSearches.RemoveAt(RecentSearches.Count - 1);
        }
        PersistRecentSearches();
    }

    public void RemoveRecentSearch(string query)
    {
        var entry = RecentSearches.FirstOrDefault(r => string.Equals(r.Query, query, StringComparison.OrdinalIgnoreCase));
        if (entry is not null && RecentSearches.Remove(entry))
        {
            PersistRecentSearches();
        }
    }

    [RelayCommand]
    public void ClearRecentSearches()
    {
        // Pins are deliberate — "Clear" removes history only
        foreach (var entry in RecentSearches.Where(r => !r.IsPinned).ToList())
        {
            RecentSearches.Remove(entry);
        }
        PersistRecentSearches();
    }

    /// <summary>Re-runs a history entry: sets the query (debounced search fires as usual).
    /// Applying an entry records nothing — only opening a result commits.</summary>
    public void UseRecentSearch(RecentSearchEntry entry) => Query = entry.Query;

    /// <summary>Re-computes "5 min ago"-style labels — call when the Recent list is shown.</summary>
    public void RefreshRecentTimes()
    {
        var now = DateTime.UtcNow;
        foreach (var entry in RecentSearches)
        {
            entry.RefreshRelativeTime(now);
        }
    }

    private void PersistRecentSearches()
    {
        OnPropertyChanged(nameof(HasRecentSearches));
        if (_settingsService is null)
        {
            return;
        }
        _settingsService.Current.RecentSearches = RecentSearches.Where(r => !r.IsPinned).Select(r => r.Query).ToList();
        _settingsService.Current.PinnedSearches = RecentSearches.Where(r => r.IsPinned).Select(r => r.Query).ToList();
        _settingsService.Current.RecentSearchDetails = RecentSearches
            .Where(r => r.RecordedUtc != default || r.LastOpened is not null)
            .GroupBy(r => r.Query.ToLowerInvariant())
            .ToDictionary(g => g.Key, g => new RecentSearchDetail
            {
                RecordedUtc = g.First().RecordedUtc,
                LastOpened = g.First().LastOpened is { } opened ? RecentFileRecord.From(opened) : null
            });
        _settingsService.Save();
    }

    private void OnRootsChanged(object? sender, EventArgs e)
    {
        if (_uiDispatcher is not null)
        {
            _uiDispatcher(() => _ = RefreshAndSearchSafeAsync());
            return;
        }

        _ = RefreshAndSearchSafeAsync();
    }

    private async Task RefreshAndSearchSafeAsync()
    {
        try
        {
            await RefreshScopesAsync().ConfigureAwait(true);
            await ExecuteSearchImmediateAsync().ConfigureAwait(true);
        }
        catch
        {
        }
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await RefreshScopesAsync(cancellationToken).ConfigureAwait(true);
        await ExecuteSearchImmediateAsync(cancellationToken).ConfigureAwait(true);
    }

    public async Task RefreshScopesAsync(CancellationToken cancellationToken = default)
    {
        var roots = await _rootService.GetAllRootsAsync(cancellationToken).ConfigureAwait(true);
        _lastRoots = roots;
        RefreshFreshness();
        var currentRootId = SelectedScope?.RootId;

        ScopeOptions.Clear();
        var allOption = new SearchScopeOption(null, Loc.T("All enabled locations"));
        ScopeOptions.Add(allOption);

        foreach (var root in roots)
        {
            ScopeOptions.Add(new SearchScopeOption(root.Id, root.Name));
        }

        SelectedScope = ScopeOptions.FirstOrDefault(s => s.RootId == currentRootId) ?? allOption;
    }

    partial void OnQueryChanged(string value)
    {
        UpdateFilterChips(value);
        UpdatePastSearchSuggestions(value);
        UpdateAutocomplete(value);
        _ = TriggerDebouncedSearchAsync();
    }

    // ---- Typed filters as chips (ext:, in:, size:, modified:, text:) ----

    public ObservableCollection<FilterToken> FilterChips { get; } = [];

    public bool HasFilterChips => FilterChips.Count > 0;

    private void UpdateFilterChips(string value)
    {
        var chips = SearchQuery.FilterTokens(value);
        if (chips.SequenceEqual(FilterChips))
        {
            return;
        }
        FilterChips.Clear();
        foreach (var chip in chips)
        {
            FilterChips.Add(chip);
        }
        OnPropertyChanged(nameof(HasFilterChips));
    }

    /// <summary>The chip's ✕: drop that filter from the typed query.</summary>
    public void RemoveFilterChip(FilterToken chip) => Query = SearchQuery.RemoveToken(Query, chip.Token);

    // ---- Past searches offered while typing ----

    public const int MaxPastSearchSuggestions = 3;

    public ObservableCollection<string> PastSearchSuggestions { get; } = [];

    public bool HasPastSearchSuggestions => PastSearchSuggestions.Count > 0;

    private void UpdatePastSearchSuggestions(string value)
    {
        var typed = value.Trim();
        var matches = _historyMode != RecentHistoryMode.Searches || typed.Length < 2
            ? []
            : RecentSearches
                .Select(r => r.Query)
                .Where(q => !string.Equals(q, typed, StringComparison.OrdinalIgnoreCase) && TextFold.Fold(q).Contains(TextFold.Fold(typed), StringComparison.Ordinal))
                .OrderByDescending(q => TextFold.StartsWithFolded(q, typed))
                .Take(MaxPastSearchSuggestions)
                .ToList();
        if (matches.SequenceEqual(PastSearchSuggestions))
        {
            return;
        }
        PastSearchSuggestions.Clear();
        foreach (var q in matches)
        {
            PastSearchSuggestions.Add(q);
        }
        OnPropertyChanged(nameof(HasPastSearchSuggestions));
    }

    // ---- Favourites (starred files and folders) ----

    public const int MaxFavorites = 24;

    public ObservableCollection<SearchResult> Favorites { get; } = [];

    public bool HasFavorites => Favorites.Count > 0;

    public bool IsFavorite(SearchResult? result) =>
        result is not null && Favorites.Any(f => string.Equals(f.FullPath, result.FullPath, StringComparison.OrdinalIgnoreCase));

    /// <summary>Star or unstar; a new star goes to the front.</summary>
    public void ToggleFavorite(SearchResult result)
    {
        if (string.IsNullOrWhiteSpace(result.FullPath))
        {
            return;
        }
        var existing = Favorites.FirstOrDefault(f => string.Equals(f.FullPath, result.FullPath, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            Favorites.Remove(existing);
        }
        else
        {
            Favorites.Insert(0, RecentFileRecord.From(result).ToSearchResult());
            while (Favorites.Count > MaxFavorites)
            {
                Favorites.RemoveAt(Favorites.Count - 1);
            }
        }
        OnPropertyChanged(nameof(HasFavorites));
        if (_settingsService is not null)
        {
            _settingsService.Current.Favorites = Favorites.Select(RecentFileRecord.From).ToList();
            _settingsService.Save();
        }
    }

    // ---- Inline autocomplete (ghost text) ----

    /// <summary>Grey text drawn after the typed query; empty = no suggestion.</summary>
    [ObservableProperty]
    private string _autocompleteSuffix = string.Empty;

    private bool _autocompleteEnabled;
    private AutocompleteSuggestion? _suggestion;
    private string? _autocompleteDismissedFor;
    private bool _acceptingAutocomplete;
    private CancellationTokenSource? _autocompleteCts;
    private IReadOnlyList<string>? _knownExtensions;
    private Task? _knownExtensionsLoad;

    /// <summary>The latest asynchronous suggestion work (index lookup / extension load) — for tests.</summary>
    public Task AutocompleteTask { get; private set; } = Task.CompletedTask;

    public bool AutocompleteEnabled
    {
        get => _autocompleteEnabled;
        set
        {
            if (_autocompleteEnabled == value)
            {
                return;
            }
            _autocompleteEnabled = value;
            if (_settingsService is not null)
            {
                _settingsService.Current.AutocompleteEnabled = value;
                _settingsService.Save();
            }
            OnPropertyChanged();
            UpdateAutocomplete(Query);
        }
    }

    /// <summary>Also list files whose TEXT matches, after the name results.</summary>
    public bool SearchFileContents
    {
        get => _searchService.SearchFileContents;
        set
        {
            if (_searchService.SearchFileContents == value)
            {
                return;
            }
            _searchService.SearchFileContents = value;
            if (_settingsService is not null)
            {
                _settingsService.Current.SearchFileContents = value;
                _settingsService.Save();
            }
            OnPropertyChanged();
            _ = ExecuteSearchImmediateAsync();
        }
    }

    /// <summary>Tab / →: the query becomes the suggestion. False when there is none (key acts as usual).</summary>
    public bool AcceptAutocomplete()
    {
        if (_suggestion is not { } suggestion || AutocompleteSuffix.Length == 0)
        {
            return false;
        }
        _acceptingAutocomplete = true;
        try
        {
            Query = suggestion.Accepted;
        }
        finally
        {
            _acceptingAutocomplete = false;
        }
        SetSuggestion(null);
        return true;
    }

    /// <summary>Esc: hide the suggestion for the current text (it returns once the text changes).</summary>
    public void DismissAutocomplete()
    {
        _autocompleteDismissedFor = Query;
        _autocompleteCts?.Cancel();
        SetSuggestion(null);
    }

    private void SetSuggestion(AutocompleteSuggestion? suggestion)
    {
        _suggestion = suggestion;
        AutocompleteSuffix = suggestion?.GhostSuffix ?? string.Empty;
    }

    private void UpdateAutocomplete(string text)
    {
        _autocompleteCts?.Cancel();
        _autocompleteCts = null;
        if (_acceptingAutocomplete || !_autocompleteEnabled || string.IsNullOrEmpty(text) || text == _autocompleteDismissedFor)
        {
            SetSuggestion(null);
            return;
        }
        _autocompleteDismissedFor = null;

        // Keep the current suggestion while the typed text still runs along it.
        if (_suggestion is { } current
            && current.Accepted.Length > text.Length
            && !char.IsWhiteSpace(text[^1])
            && TextFold.StartsWithFolded(current.Accepted, text))
        {
            SetSuggestion(current with { GhostSuffix = current.Accepted[text.Length..] });
            return;
        }

        var sw = Stopwatch.StartNew();
        if (_knownExtensionsLoad is null && text.Contains(SearchQuery.ExtKeyword, StringComparison.OrdinalIgnoreCase))
        {
            AutocompleteTask = LoadKnownExtensionsAsync(); // recomputes when loaded
        }
        var sync = AutocompleteEngine.Suggest(
            text,
            _historyMode == RecentHistoryMode.Searches ? RecentSearches.Select(r => r.Query).ToList() : [],
            _knownExtensions ?? [],
            _lastRoots.Select(r => r.Name).ToList());
        if (sync is not null)
        {
            SetSuggestion(sync);
            Trace.WriteLine($"[AutocompletePerf] '{text}' source={sync.Source} ms={sw.Elapsed.TotalMilliseconds:0.00}");
            return;
        }
        SetSuggestion(null);

        if (AutocompleteEngine.NamePrefix(text) is { } prefix)
        {
            // Suggest only names the completed query can find: typed in:/ext: narrow the lookup.
            var parsed = SearchQuery.Parse(text);
            IReadOnlyList<long>? rootIds = SelectedScope?.RootId is { } scopeId ? [scopeId] : null;
            if (parsed.Locations.Count > 0)
            {
                rootIds = SearchQuery.ResolveLocations(parsed.Locations, _lastRoots);
                if (rootIds is { Count: 0 })
                {
                    return; // unknown location: the search finds nothing either
                }
            }
            var extensions = parsed.Extensions.Count > 0 ? parsed.Extensions : null;
            var cts = new CancellationTokenSource();
            _autocompleteCts = cts;
            AutocompleteTask = LookupNameAsync(text, prefix, rootIds, extensions, sw, cts.Token);
        }
    }

    private async Task LookupNameAsync(
        string text, string prefix, IReadOnlyList<long>? rootIds, IReadOnlyList<string>? extensions, Stopwatch sw, CancellationToken ct)
    {
        try
        {
            // Microsoft.Data.Sqlite runs synchronously — keep it off the UI thread.
            var lookupMs = 0.0;
            var name = await Task.Run(async () =>
            {
                var lookup = Stopwatch.StartNew();
                var found = await _searchService.SuggestNameAsync(prefix, rootIds, extensions, ct).ConfigureAwait(false);
                lookupMs = lookup.Elapsed.TotalMilliseconds;
                return found;
            }, ct).ConfigureAwait(true);
            if (ct.IsCancellationRequested || Query != text || !_autocompleteEnabled)
            {
                return;
            }
            var suggestion = name is null ? null : AutocompleteEngine.FromName(text, name);
            RunOnUi(() =>
            {
                if (Query == text && !ct.IsCancellationRequested)
                {
                    SetSuggestion(suggestion);
                }
            });
            Trace.WriteLine($"[AutocompletePerf] '{text}' source={(suggestion is null ? "none" : suggestion.Source.ToString())} ms={sw.Elapsed.TotalMilliseconds:0.00} lookup={lookupMs:0.00}");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Autocomplete] lookup '{prefix}' failed: {ex.Message}");
        }
    }

    private Task LoadKnownExtensionsAsync()
    {
        return _knownExtensionsLoad ??= LoadAsync();

        async Task LoadAsync()
        {
            try
            {
                var extensions = await Task.Run(() => _searchService.GetKnownExtensionsAsync()).ConfigureAwait(true);
                RunOnUi(() =>
                {
                    _knownExtensions = extensions;
                    // Recompute for whatever is typed now (the user may have typed on while it loaded).
                    if (_suggestion is null && Query.Contains(SearchQuery.ExtKeyword, StringComparison.OrdinalIgnoreCase))
                    {
                        UpdateAutocomplete(Query);
                    }
                });
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[Autocomplete] extension list failed: {ex.Message}");
                _knownExtensionsLoad = null;
            }
        }
    }

    private void RunOnUi(Action action)
    {
        if (_uiDispatcher is not null)
        {
            _uiDispatcher(action);
        }
        else
        {
            action();
        }
    }

    partial void OnSelectedScopeChanged(SearchScopeOption value)
    {
        if (value is null)
        {
            return;
        }

        // Changing temporary scope never starts a scan or alters Enabled state
        _ = ExecuteSearchImmediateAsync();
    }

    partial void OnSelectedFileTypeFilterChanged(SearchFileTypeFilter value)
    {
        _searchService.FileTypeFilter = value;
        _ = ExecuteSearchImmediateAsync();
    }

    [ObservableProperty]
    private SearchSortOrder _selectedSortOrder = SearchSortOrder.Relevance;

    [ObservableProperty]
    private ModifiedWithin _selectedModifiedWithin = ModifiedWithin.Any;

    partial void OnSelectedSortOrderChanged(SearchSortOrder value) => ApplyRefinement();

    partial void OnSelectedModifiedWithinChanged(ModifiedWithin value) => ApplyRefinement();

    private void ApplyRefinement()
    {
        _searchService.Refinement = new SearchRefinement(SelectedSortOrder, SelectedModifiedWithin);
        _ = ExecuteSearchImmediateAsync();
    }

    public void SetFileTypeFilter(SearchFileTypeFilter filter)
    {
        SelectedFileTypeFilter = filter;
    }

    public void SetResultLimit(int limit)
    {
        _searchService.ResultLimit = Math.Clamp(limit, 10, 500);
        _ = ExecuteSearchImmediateAsync();
    }

    public void SetGlobalExclusions(string excludedExtensions, string excludedPrefixes)
    {
        _searchService.GlobalExcludedExtensions = excludedExtensions ?? string.Empty;
        _searchService.GlobalExcludedPrefixes = excludedPrefixes ?? string.Empty;
        _ = ExecuteSearchImmediateAsync();
    }

    partial void OnCurrentPresentationModeChanged(PresentationMode value)
    {
        OnPropertyChanged(nameof(IsWindows11LauncherMode));
        OnPropertyChanged(nameof(IsRightDrawerMode));
        OnPropertyChanged(nameof(IsTopBarMode));
        PresentationModeChanged?.Invoke(this, value);
    }

    private async Task TriggerDebouncedSearchAsync()
    {
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        var cts = new CancellationTokenSource();
        _searchCts = cts;

        try
        {
            if (DebounceMilliseconds > 0)
            {
                await Task.Delay(DebounceMilliseconds, cts.Token).ConfigureAwait(true);
            }
            await ExecuteSearchCoreAsync(cts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async Task ExecuteSearchImmediateAsync(CancellationToken cancellationToken = default)
    {
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _searchCts = cts;

        try
        {
            await ExecuteSearchCoreAsync(cts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ExecuteSearchCoreAsync(CancellationToken cancellationToken)
    {
        var trimmed = Query?.Trim() ?? string.Empty;
        // Generation counter — a superseded/cancelled query must never leave
        // IsSearching stuck true (the ring would never clear). Only the latest
        // invocation's finally clears the flag.
        var generation = ++_searchGeneration;
        IsSearching = true;

        try
        {
            if (string.IsNullOrEmpty(trimmed))
            {
                Results.Clear();
                _seenResultIds.Clear();
                _searchOffset = 0;
                HasMoreResults = false; // reset stale page state — else the button lingers on empty state
                SelectedResult = null;
                HasNoResults = true;
                LastQueryDurationMs = 0;
                StatusText = Loc.T("Search your indexed locations");
                return;
            }

            var sw = Stopwatch.StartNew();

        // Offload the synchronous SQLite/FTS5 work to a threadpool thread — Microsoft.Data.Sqlite
        // is synchronous internally, so awaiting it directly blocked the UI thread during typing.
        // Each query opens its own connection and WAL mode allows concurrent readers, so
        // overlapping (superseded) queries are safe; stale results are dropped by the
        // cancellation check below before touching Results.
        var scope = SelectedScope;
        var queueWaitMs = -1L;
        var sqlMs = -1L;
        var items = await Task.Run(
            async () =>
            {
                // First line inside the task body — time spent queued on the pool
                queueWaitMs = sw.ElapsedMilliseconds;
                var sqlSw = Stopwatch.StartNew();
                var r = scope is null || scope.IsAllEnabledLocations
                    ? await _searchService.SearchPageAsync(trimmed, null, 0, cancellationToken).ConfigureAwait(false)
                    : await _searchService.SearchPageAsync(trimmed, new List<long> { scope.RootId!.Value }, 0, cancellationToken).ConfigureAwait(false);
                sqlMs = sqlSw.ElapsedMilliseconds;
                return r;
            },
            cancellationToken).ConfigureAwait(true);

            cancellationToken.ThrowIfCancellationRequested();
            sw.Stop();
            LastQueryDurationMs = sw.Elapsed.TotalMilliseconds;
            var uiMs = sw.ElapsedMilliseconds - Math.Max(0, queueWaitMs) - Math.Max(0, sqlMs);
            System.Diagnostics.Trace.WriteLine(
                $"[SearchPerf] '{trimmed}' queueWait={queueWaitMs}ms sql={sqlMs}ms ui={uiMs}ms total={sw.ElapsedMilliseconds}ms");

            Results.Clear();
            _seenResultIds.Clear();
            foreach (var item in items.Items)
            {
                Results.Add(item);
                _seenResultIds.Add(item.Id);
            }
            _searchOffset = items.Items.Count;
            HasMoreResults = items.HasMore;

            SelectedResult = Results.FirstOrDefault();
            HasNoResults = Results.Count == 0;
            StatusText = Results.Count == 0 && _searchService.LastUnknownLocation is { } unknownLocation
                ? Loc.F("No location named {0}", unknownLocation)
                : ResultCountText(Results.Count, LastQueryDurationMs);
        }
        finally
        {
            if (generation == _searchGeneration)
            {
                IsSearching = false;
            }
        }
    }

    /// <summary>
    /// Fetches the next page of the current query and appends it — the OFFSET
    /// continuation keeps ordering stable via the f.Id tiebreaker. A new keystroke
    /// cancels any in-flight page load along with the search itself.
    /// </summary>
    public async Task LoadMoreResultsAsync()
    {
        if (!HasMoreResults)
        {
            return;
        }

        var trimmed = Query?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            return;
        }

        _loadMoreCts?.Cancel();
        _loadMoreCts?.Dispose();
        var cts = new CancellationTokenSource();
        _loadMoreCts = cts;

        var scope = SelectedScope;
        var offset = _searchOffset;
        var generation = _searchGeneration;

        try
        {
            var page = await Task.Run(
                async () => scope is null || scope.IsAllEnabledLocations
                    ? await _searchService.SearchPageAsync(trimmed, null, offset, cts.Token).ConfigureAwait(false)
                    : await _searchService.SearchPageAsync(trimmed, new List<long> { scope.RootId!.Value }, offset, cts.Token).ConfigureAwait(false),
                cts.Token).ConfigureAwait(true);

            if (cts.Token.IsCancellationRequested || generation != _searchGeneration)
            {
                return;
            }

            // The substring fallback has its own ordering — the same row can surface
            // again on a later page; skip anything already shown
            foreach (var item in page.Items)
            {
                if (_seenResultIds.Add(item.Id))
                {
                    Results.Add(item);
                }
            }
            _searchOffset += page.Items.Count;
            HasMoreResults = page.HasMore;
            StatusText = ResultCountText(Results.Count, LastQueryDurationMs);
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void SelectScopeByShortcutIndex(int shortcutNumber)
    {
        // Spec Section 24: Ctrl + 0 -> All enabled roots, Ctrl + 1 -> root 1, Ctrl + 2 -> root 2, etc.
        if (shortcutNumber < 0 || shortcutNumber >= ScopeOptions.Count)
        {
            return;
        }

        SelectedScope = ScopeOptions[shortcutNumber];
    }

    public void SetPresentationMode(PresentationMode mode)
    {
        CurrentPresentationMode = mode;
    }

    [RelayCommand]
    public void MoveSelectionDown()
    {
        if (Results.Count == 0)
        {
            return;
        }

        if (SelectedResult is null)
        {
            SelectedResult = Results[0];
            return;
        }

        var index = Results.IndexOf(SelectedResult);
        if (index < Results.Count - 1)
        {
            SelectedResult = Results[index + 1];
        }
    }

    [RelayCommand]
    public void MoveSelectionUp()
    {
        if (Results.Count == 0)
        {
            return;
        }

        if (SelectedResult is null)
        {
            SelectedResult = Results[0];
            return;
        }

        var index = Results.IndexOf(SelectedResult);
        if (index > 0)
        {
            SelectedResult = Results[index - 1];
        }
    }

    [RelayCommand]
    public void OpenSelectedResult()
    {
        if (SelectedResult is null)
        {
            return;
        }

        OpenResultItem(SelectedResult);
    }

    /// <summary>
    /// Raised when a result no longer exists on disk/UNC — MainWindow shows a
    /// "Item not found" dialog. Item carries the stale SearchResult.
    /// </summary>
    public event EventHandler<SearchResult>? ItemNotFound;

    /// <summary>
    /// Moved/deleted on the server: drop the row and any recent-file entry right away so
    /// the user isn't offered it again; ItemNotFound lets the host repair the index.
    /// </summary>
    public void HandleMissingResult(SearchResult result)
    {
        StatusText = Loc.F("'{0}' was moved or deleted — removed from results", result.Name);
        Results.Remove(result);
        RemoveRecentFileByPath(result.FullPath, persist: true);
        ItemNotFound?.Invoke(this, result);
    }

    public void OpenResultItem(SearchResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (!_explorerService.OpenResult(result))
        {
            HandleMissingResult(result);
            return;
        }

        RecordRecentSearch(result);
        RecordRecentFile(result);
        RequestCloseLauncher?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void RevealSelectedResultInExplorer()
    {
        if (SelectedResult is null)
        {
            return;
        }

        RevealResultItemInExplorer(SelectedResult);
    }

    public void RevealResultItemInExplorer(SearchResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (!_explorerService.RevealInExplorer(result))
        {
            HandleMissingResult(result);
            return;
        }

        RecordRecentSearch(result);
        RecordRecentFile(result);
        RequestCloseLauncher?.Invoke(this, EventArgs.Empty);
    }

    public void ShowResultItemProperties(SearchResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (!_explorerService.ShowProperties(result))
        {
            HandleMissingResult(result);
            return;
        }

        RecordRecentSearch(result);
        RequestCloseLauncher?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void CloseLauncher()
    {
        RequestCloseLauncher?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void TogglePresentationMode()
    {
        CurrentPresentationMode = PresentationModes.Next(CurrentPresentationMode);
    }

    [RelayCommand]
    public void ToggleSettingsView()
    {
        IsSettingsOpen = !IsSettingsOpen;
    }

    /// <summary>"1 result · 4.2 ms (local)" or "14 results · …".</summary>
    private static string ResultCountText(int count, double ms) =>
        Loc.F(count == 1 ? "{0} result · {1} ms (local)" : "{0} results · {1} ms (local)", count, ms.ToString("0.0"));
}
