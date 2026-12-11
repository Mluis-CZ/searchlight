using Searchlight.Core.Models;
using Searchlight.Core.Services;
using Searchlight.Core.ViewModels;
using Xunit;

namespace Searchlight.Tests;

/// <summary>
/// Recent-searches recording rules: a query is committed only on an explicit action
/// (result opened) or after the idle delay with results — never per debounce tick.
/// Strict-prefix entries recorded within 10s are merged (junk partials).
/// </summary>
public sealed class RecentSearchHistoryTests
{
    private sealed class FakeSearchService : ISearchService
    {
        public int ResultLimit { get; set; } = 50;
        public SearchFileTypeFilter FileTypeFilter { get; set; } = SearchFileTypeFilter.All;
        public string GlobalExcludedExtensions { get; set; } = string.Empty;
        public string GlobalExcludedPrefixes { get; set; } = string.Empty;

        private static readonly SearchResult Hit = new()
        {
            Id = 1,
            Name = "diablo.txt",
            FullPath = @"C:\x\diablo.txt",
            RootId = 1,
            RootName = "Docs"
        };

        public Task<IReadOnlyList<SearchResult>> SearchAsync(string query, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SearchResult>>([Hit]);
        public Task<IReadOnlyList<SearchResult>> SearchAsync(string query, long rootId, CancellationToken cancellationToken = default)
            => SearchAsync(query, cancellationToken);
        public Task<IReadOnlyList<SearchResult>> SearchAsync(string query, IReadOnlyList<long> enabledRootIds, CancellationToken cancellationToken = default)
            => SearchAsync(query, cancellationToken);
        public Task<SearchPage> SearchPageAsync(string query, IReadOnlyList<long>? enabledRootIds, int offset, CancellationToken cancellationToken = default)
            => Task.FromResult(offset == 0 ? new SearchPage([Hit], false) : new SearchPage([], false));
    }

    private sealed class FakeRoots : ISearchRootService
    {
        public event EventHandler? RootsChanged;
        public Task<IReadOnlyList<SearchRoot>> GetAllRootsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SearchRoot>>(
                [new SearchRoot { Id = 1, Name = "Docs", Path = @"C:\x", Enabled = true }]);
        public Task<IReadOnlyList<SearchRoot>> GetEnabledRootsAsync(CancellationToken cancellationToken = default)
            => GetAllRootsAsync(cancellationToken);
        public Task<SearchRoot> AddRootAsync(string name, string uncPath, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SearchRoot> AddRootAsync(string name, string uncPath, string excludedExtensions, string excludedPrefixes, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task UpdateRootAsync(long rootId, string name, string uncPath, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task UpdateRootAsync(long rootId, string name, string uncPath, string excludedExtensions, string excludedPrefixes, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task SetRootEnabledAsync(long rootId, bool enabled, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task UpdateRootStatusAsync(long rootId, SearchRootStatus status, string? errorMessage = null, DateTime? lastScanUtc = null, DateTime? lastSyncUtc = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<(bool IsAccessible, string? ErrorMessage)> TestRootAccessibilityAsync(long rootId, CancellationToken cancellationToken = default) => Task.FromResult((true, (string?)null));
        public Task RemoveRootAsync(long rootId, CancellationToken ct = default) => throw new NotImplementedException();
    }

    private sealed class FakeExplorer : IExplorerService
    {
        public bool ItemExists { get; set; } = true;
        public bool OpenResult(SearchResult result) => ItemExists;
        public bool RevealInExplorer(SearchResult result) => ItemExists;
        public bool OpenWithDefaultAssociation(SearchResult result) => true;
        public bool ShowProperties(SearchResult result) => true;
    }

    private sealed class FakeSettings : IUserSettingsService
    {
        public UserSettings Current { get; set; } = new();
        public void Load() { }
        public void Save() { }
    }

    private static SearchViewModel MakeVm(IUserSettingsService? settings = null, FakeExplorer? explorer = null)
    {
        var vm = new SearchViewModel(new FakeSearchService(), new FakeRoots(), explorer ?? new FakeExplorer(), a => a(), settings);
        vm.DebounceMilliseconds = 0;
        return vm;
    }

    private static SearchResult File(string path) => new()
    {
        Id = path.GetHashCode(),
        Name = System.IO.Path.GetFileName(path),
        FullPath = path,
        ParentPath = System.IO.Path.GetDirectoryName(path) ?? string.Empty,
        RootId = 1,
        RootName = "Docs",
        Extension = System.IO.Path.GetExtension(path)
    };

    private static void Commit(SearchViewModel vm, string query)
    {
        vm.Query = query;
        vm.OpenResultItem(File($@"C:\x\{query}.txt"));
    }

    [Fact]
    public void PinnedSearch_StaysOnTop_SurvivesClearAndCap_AndPersists()
    {
        var settings = new FakeSettings();
        var vm = MakeVm(settings);
        Commit(vm, "frame");
        Commit(vm, "carrier");
        vm.TogglePinRecentSearch(vm.RecentSearches.Single(r => r.Query == "frame"));

        // New searches land below the pin
        Commit(vm, "diablo");
        Assert.Equal(["frame", "diablo", "carrier"], vm.RecentSearches.Select(r => r.Query));

        // Re-opening the pinned query refreshes it in place (doesn't unpin or move)
        Commit(vm, "frame");
        Assert.True(vm.RecentSearches[0].IsPinned);
        Assert.Equal("frame", vm.RecentSearches[0].Query);

        // The 15-entry cap only applies to history, never to pins
        for (var i = 0; i < SearchViewModel.MaxRecentSearches + 5; i++)
        {
            Commit(vm, $"query{i:00}");
        }
        Assert.Equal("frame", vm.RecentSearches[0].Query);
        Assert.Equal(SearchViewModel.MaxRecentSearches, vm.RecentSearches.Count(r => !r.IsPinned));

        // Clear keeps pins; settings round-trip keeps them pinned and first
        vm.ClearRecentSearches();
        Assert.Equal("frame", Assert.Single(vm.RecentSearches).Query);
        Assert.Equal(["frame"], settings.Current.PinnedSearches);
        var reloaded = MakeVm(settings);
        Assert.True(Assert.Single(reloaded.RecentSearches).IsPinned);
    }

    [Fact]
    public void Unpin_MovesEntryToTopOfHistory()
    {
        var vm = MakeVm();
        Commit(vm, "alpha");
        Commit(vm, "beta");
        var alpha = vm.RecentSearches.Single(r => r.Query == "alpha");
        vm.TogglePinRecentSearch(alpha);
        Commit(vm, "gamma");
        vm.TogglePinRecentSearch(alpha);

        Assert.False(alpha.IsPinned);
        Assert.Equal(["alpha", "gamma", "beta"], vm.RecentSearches.Select(r => r.Query));
    }

    [Fact]
    public void Favorites_Toggle_PersistAndReload()
    {
        var settings = new FakeSettings();
        var vm = MakeVm(settings);
        var a = File(@"C:\x\a.dwg");
        var b = File(@"C:\x\b.dwg");

        vm.ToggleFavorite(a);
        vm.ToggleFavorite(b);
        Assert.True(vm.HasFavorites);
        Assert.Equal([b.FullPath, a.FullPath], vm.Favorites.Select(f => f.FullPath));
        Assert.True(vm.IsFavorite(File(@"C:\X\A.DWG"))); // paths compare case-insensitively

        var reloaded = MakeVm(settings);
        Assert.Equal([b.FullPath, a.FullPath], reloaded.Favorites.Select(f => f.FullPath));

        reloaded.ToggleFavorite(b);
        Assert.Equal([a.FullPath], settings.Current.Favorites.Select(f => f.FullPath));
    }

    [Fact]
    public void PastSearches_AreOfferedWhileTyping_ButNotTheExactQuery()
    {
        var vm = MakeVm();
        Commit(vm, "pump frame");
        Commit(vm, "valve");
        Commit(vm, "pump");

        vm.Query = "pu";
        Assert.Equal(["pump", "pump frame"], vm.PastSearchSuggestions);
        vm.Query = "pump";
        Assert.Equal(["pump frame"], vm.PastSearchSuggestions);
        vm.Query = "x";
        Assert.False(vm.HasPastSearchSuggestions);
    }

    [Fact]
    public void FilterChips_FollowTheTypedQuery_AndRemoveEditsIt()
    {
        var vm = MakeVm();
        vm.Query = "pump ext:dwg size:>1MB";
        Assert.Equal(2, vm.FilterChips.Count);
        vm.RemoveFilterChip(vm.FilterChips[0]);
        Assert.Equal("pump size:>1MB", vm.Query);
        Assert.Single(vm.FilterChips);
    }

    [Fact]
    public void FilesMode_RecordsOpenedFile_AndNotTheQuery()
    {
        var vm = MakeVm();
        vm.HistoryMode = RecentHistoryMode.Files;
        vm.Query = "diablo";

        vm.OpenResultItem(File(@"C:\x\diablo.txt"));

        Assert.Empty(vm.RecentSearches);
        Assert.Equal(@"C:\x\diablo.txt", Assert.Single(vm.RecentFiles).FullPath);
        Assert.True(vm.HasRecentFiles);
        Assert.False(vm.HasRecentSearches);
    }

    [Fact]
    public void SearchesMode_RecordsQuery_AndNotTheFile()
    {
        var vm = MakeVm();
        vm.Query = "diablo";

        vm.OpenResultItem(File(@"C:\x\diablo.txt"));

        Assert.Equal("diablo", Assert.Single(vm.RecentSearches).Query);
        Assert.Empty(vm.RecentFiles);
        Assert.False(vm.HasRecentFiles);
    }

    [Fact]
    public void OnlyTheActiveHistoryIsShown_WhenBothHaveEntries()
    {
        var vm = MakeVm();
        vm.Query = "diablo";
        vm.OpenResultItem(File(@"C:\x\a.txt"));        // Searches mode → query recorded
        vm.HistoryMode = RecentHistoryMode.Files;
        vm.OpenResultItem(File(@"C:\x\b.txt"));        // Files mode → file recorded

        Assert.True(vm.HasRecentFiles);
        Assert.False(vm.HasRecentSearches);
        vm.HistoryMode = RecentHistoryMode.Searches;
        Assert.True(vm.HasRecentSearches);
        Assert.False(vm.HasRecentFiles);
        vm.HistoryMode = RecentHistoryMode.Off;
        Assert.False(vm.HasRecentSearches);
        Assert.False(vm.HasRecentFiles);
    }

    [Fact]
    public void ReopeningFile_MovesItToTop_WithoutDuplicates_AndCapsAt15()
    {
        var vm = MakeVm();
        vm.HistoryMode = RecentHistoryMode.Files;
        for (var i = 0; i < 20; i++)
        {
            vm.OpenResultItem(File($@"C:\x\f{i}.txt"));
        }
        vm.OpenResultItem(File(@"C:\X\F10.TXT")); // same file, different case

        Assert.Equal(SearchViewModel.MaxRecentFiles, vm.RecentFiles.Count);
        Assert.Equal(@"C:\X\F10.TXT", vm.RecentFiles[0].FullPath);
        Assert.Single(vm.RecentFiles, f => f.FullPath.Equals(@"C:\x\f10.txt", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void OpeningMissingRecentFile_RemovesItFromHistory()
    {
        var explorer = new FakeExplorer();
        var vm = MakeVm(explorer: explorer);
        vm.HistoryMode = RecentHistoryMode.Files;
        vm.OpenResultItem(File(@"C:\x\gone.txt"));
        Assert.Single(vm.RecentFiles);

        explorer.ItemExists = false;
        vm.OpenResultItem(vm.RecentFiles[0]);

        Assert.Empty(vm.RecentFiles);
    }

    [Fact]
    public void RecentFiles_PersistAndReload_WithMode()
    {
        var settings = new FakeSettings();
        var vm = MakeVm(settings);
        vm.HistoryMode = RecentHistoryMode.Files;
        vm.OpenResultItem(File(@"C:\x\a.pdf"));
        vm.OpenResultItem(File(@"C:\x\b.pdf"));

        var reloaded = MakeVm(settings);

        Assert.Equal(RecentHistoryMode.Files, reloaded.HistoryMode);
        Assert.Equal([@"C:\x\b.pdf", @"C:\x\a.pdf"], reloaded.RecentFiles.Select(f => f.FullPath).ToArray());
        Assert.Equal("Docs", reloaded.RecentFiles[0].RootName);
    }

    [Fact]
    public void RecordedSearch_KeepsLastOpenedFileAndTime_AcrossRestart()
    {
        var settings = new FakeSettings();
        var vm = MakeVm(settings);
        vm.Query = "diablo";
        vm.OpenResultItem(File(@"\\server\company\SALES\CAD\PUBLIC\DRAWINGS\diablo_drawing.pdf"));

        var entry = Assert.Single(vm.RecentSearches);
        Assert.Equal("diablo_drawing.pdf", entry.LastOpenedName);
        Assert.Equal("· Docs", entry.LastOpenedLocation);
        Assert.Equal("Just now", entry.RelativeTime);

        var reloaded = Assert.Single(MakeVm(settings).RecentSearches);
        Assert.Equal("diablo", reloaded.Query);
        Assert.True(reloaded.HasLastOpened);
        Assert.Equal("diablo_drawing.pdf", reloaded.LastOpenedName);
        Assert.Equal(entry.RecordedUtc, reloaded.RecordedUtc);
    }

    [Fact]
    public void LegacyEntryWithoutDetails_ShowsNoTimeOrFile()
    {
        var settings = new FakeSettings();
        settings.Current.RecentSearches = ["huk"];
        var entry = Assert.Single(MakeVm(settings).RecentSearches);
        Assert.False(entry.HasLastOpened);
        Assert.False(entry.ShowTime);
    }

    [Fact]
    public void SelectedRow_HidesTimestamp()
    {
        var vm = MakeVm();
        vm.Query = "diablo";
        vm.RecordRecentSearch();
        var entry = vm.RecentSearches[0];
        Assert.True(entry.ShowTime);
        vm.SelectedRecentSearch = entry;
        Assert.False(entry.ShowTime);
    }

    [Fact]
    public void RelativeTimeFormatter_ProducesExplorerStyleLabels()
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        var now = new DateTime(2026, 10, 30, 12, 0, 0, DateTimeKind.Local).ToUniversalTime();
        Assert.Equal("Just now", RelativeTimeFormatter.Format(now.AddSeconds(-20), now, culture));
        Assert.Equal("5 min ago", RelativeTimeFormatter.Format(now.AddMinutes(-5), now, culture));
        Assert.Equal(now.AddHours(-3).ToLocalTime().ToString("t", culture), RelativeTimeFormatter.Format(now.AddHours(-3), now, culture));
        Assert.Equal("Yesterday", RelativeTimeFormatter.Format(now.AddDays(-1), now, culture));
        Assert.Equal("Monday", RelativeTimeFormatter.Format(now.AddDays(-4), now, culture));
        Assert.Equal(now.AddDays(-20).ToLocalTime().ToString("d", culture), RelativeTimeFormatter.Format(now.AddDays(-20), now, culture));
        Assert.Equal(string.Empty, RelativeTimeFormatter.Format(default, now, culture));
    }

    [Fact]
    public void LegacyToggleOff_MigratesToOffMode()
    {
        var settings = new FakeSettings();
        settings.Current.RecentHistoryEnabled = false; // older settings.json, no HistoryMode
        Assert.Equal(RecentHistoryMode.Off, MakeVm(settings).HistoryMode);
    }

    [Fact]
    public void LegacyCleanup_RunsOnlyOnce()
    {
        var settings = new FakeSettings();
        settings.Current.RecentSearches = ["diablo", "diab"];
        Assert.Equal(["diablo"], MakeVm(settings).RecentSearches.Select(r => r.Query).ToArray());

        // A legitimate prefix pair recorded after the cleanup must survive restarts
        settings.Current.RecentSearches = ["part 2", "part"];
        Assert.Equal(["part 2", "part"], MakeVm(settings).RecentSearches.Select(r => r.Query).ToArray());
    }

    [Fact]
    public async Task ApplyingRecentEntry_DoesNotRecordOrReorder_UntilResultOpened()
    {
        var vm = MakeVm();
        vm.RecentSearches.Add(new RecentSearchEntry("alpha"));
        vm.RecentSearches.Add(new RecentSearchEntry("diablo"));

        vm.UseRecentSearch(vm.RecentSearches[1]); // applies "diablo"
        await Task.Delay(400); // no path may record here — apply is not a commit

        Assert.Equal(["alpha", "diablo"], vm.RecentSearches.Select(r => r.Query).ToArray());

        // Opening a result is a real commit — the query legitimately becomes newest
        vm.OpenResultItem(new SearchResult
        {
            Id = 1,
            Name = "diablo.txt",
            FullPath = @"C:\x\diablo.txt",
            RootId = 1,
            RootName = "Docs"
        });
        Assert.Equal("diablo", vm.RecentSearches[0].Query);
    }

    [Fact]
    public void QueryShorterThanTwoChars_IsIgnored()
    {
        var vm = MakeVm();
        vm.Query = "d"; // 1 char → rejected
        vm.RecordRecentSearch();
        vm.Query = "hu"; // 2 chars → accepted
        vm.RecordRecentSearch();
        var entry = Assert.Single(vm.RecentSearches);
        Assert.Equal("hu", entry.Query);
    }

    [Fact]
    public void StoredHistory_DropsShortAndStrictPrefixEntries()
    {
        var settings = new FakeSettings();
        settings.Current.RecentSearches = ["diablo", "d", "hu", "diab", "part", "par"];

        var vm = MakeVm(settings);

        // "d" < 2 chars → dropped; "diab" → strict prefix of "diablo";
        // "par" → strict prefix of "part". "hu" is 2 chars and not a prefix → kept.
        Assert.Equal(["diablo", "hu", "part"], vm.RecentSearches.Select(r => r.Query).ToArray());
        Assert.Equal(["diablo", "hu", "part"], settings.Current.RecentSearches); // persisted cleanup
    }

    [Fact]
    public async Task TypingPartialQueries_ThenOpeningResult_RecordsOnlyFinalQuery()
    {
        var vm = MakeVm();

        foreach (var q in new[] { "d", "di", "dia", "diab", "diabl", "diablo" })
        {
            vm.Query = q;
            await Task.Delay(60);
        }
        await Task.Delay(300); // let the last debounced search settle

        Assert.Empty(vm.RecentSearches); // typing/debounce alone must not record

        vm.OpenResultItem(new SearchResult
        {
            Id = 1,
            Name = "diablo.txt",
            FullPath = @"C:\x\diablo.txt",
            RootId = 1,
            RootName = "Docs"
        });

        var entry = Assert.Single(vm.RecentSearches);
        Assert.Equal("diablo", entry.Query);
    }

    [Fact]
    public void StrictPrefixRecordedWithin10Seconds_IsReplacedByLongerQuery()
    {
        var vm = MakeVm();
        vm.Query = "diabl";
        vm.RecordRecentSearch();
        vm.Query = "diablo";
        vm.RecordRecentSearch();

        var entry = Assert.Single(vm.RecentSearches);
        Assert.Equal("diablo", entry.Query);
    }

    [Fact]
    public void StrictPrefixOlderThan10Seconds_IsKeptAsSeparateSearch()
    {
        var vm = MakeVm();
        vm.Query = "diabl";
        vm.RecordRecentSearch();
        vm.RecentSearches[0].RecordedUtc = DateTime.UtcNow - TimeSpan.FromSeconds(30);

        vm.Query = "diablo";
        vm.RecordRecentSearch();

        Assert.Equal(2, vm.RecentSearches.Count);
        Assert.Equal("diablo", vm.RecentSearches[0].Query);
        Assert.Equal("diabl", vm.RecentSearches[1].Query);
    }
}
