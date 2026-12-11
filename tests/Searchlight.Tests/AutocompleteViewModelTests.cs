using Searchlight.Core.Models;
using Searchlight.Core.Services;
using Searchlight.Core.ViewModels;

namespace Searchlight.Tests;

public sealed class AutocompleteViewModelTests
{
    private sealed class FakeSearch : ISearchService
    {
        public int ResultLimit { get; set; } = 50;
        public SearchFileTypeFilter FileTypeFilter { get; set; } = SearchFileTypeFilter.All;
        public string GlobalExcludedExtensions { get; set; } = string.Empty;
        public string GlobalExcludedPrefixes { get; set; } = string.Empty;
        public Dictionary<string, string> Names { get; } = new(StringComparer.OrdinalIgnoreCase);
        public long? LastScope { get; private set; }
        public IReadOnlyList<string>? LastExtensions { get; private set; }
        public TaskCompletionSource? Gate { get; set; }
        public List<string> Lookups { get; } = [];

        public Task<IReadOnlyList<SearchResult>> SearchAsync(string query, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SearchResult>>([]);
        public Task<IReadOnlyList<SearchResult>> SearchAsync(string query, long rootId, CancellationToken cancellationToken = default)
            => SearchAsync(query, cancellationToken);
        public Task<IReadOnlyList<SearchResult>> SearchAsync(string query, IReadOnlyList<long> enabledRootIds, CancellationToken cancellationToken = default)
            => SearchAsync(query, cancellationToken);
        public Task<SearchPage> SearchPageAsync(string query, IReadOnlyList<long>? enabledRootIds, int offset, CancellationToken cancellationToken = default)
            => Task.FromResult(new SearchPage([], false));

        public async Task<string?> SuggestNameAsync(string prefix, long? scopeRootId, CancellationToken cancellationToken = default)
            => await SuggestNameAsync(prefix, scopeRootId is { } id ? [id] : null, null, cancellationToken);

        public async Task<string?> SuggestNameAsync(string prefix, IReadOnlyList<long>? rootIds, IReadOnlyList<string>? extensions, CancellationToken cancellationToken = default)
        {
            lock (Lookups) Lookups.Add(prefix);
            LastScope = rootIds is { Count: 1 } ? rootIds[0] : null;
            LastExtensions = extensions;
            if (Gate is { } gate)
            {
                await gate.Task;
            }
            return Names.TryGetValue(prefix, out var name) ? name : null;
        }

        public TaskCompletionSource? ExtensionGate { get; set; }

        public async Task<IReadOnlyList<string>> GetKnownExtensionsAsync(CancellationToken cancellationToken = default)
        {
            if (ExtensionGate is { } gate)
            {
                await gate.Task;
            }
            return ["pdf", "dwg"];
        }
    }

    private sealed class FakeRoots : ISearchRootService
    {
        public event EventHandler? RootsChanged { add { } remove { } }
        public Task<IReadOnlyList<SearchRoot>> GetAllRootsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SearchRoot>>([new SearchRoot { Id = 1, Name = "Team Photos", Path = @"C:\x", Enabled = true }]);
        public Task<IReadOnlyList<SearchRoot>> GetEnabledRootsAsync(CancellationToken cancellationToken = default) => GetAllRootsAsync(cancellationToken);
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
        public bool OpenResult(SearchResult result) => true;
        public bool RevealInExplorer(SearchResult result) => true;
        public bool OpenWithDefaultAssociation(SearchResult result) => true;
        public bool ShowProperties(SearchResult result) => true;
    }

    private sealed class FakeSettings : IUserSettingsService
    {
        public UserSettings Current { get; set; } = new();
        public int Saves { get; private set; }
        public void Load() { }
        public void Save() => Saves++;
    }

    private static (SearchViewModel Vm, FakeSearch Search, FakeSettings Settings) Make(params string[] history)
        => MakeWithMode("Searches", history);

    private static (SearchViewModel Vm, FakeSearch Search, FakeSettings Settings) MakeWithMode(string historyMode, params string[] history)
    {
        var settings = new FakeSettings();
        settings.Current.HistoryMode = historyMode;
        settings.Current.RecentSearches = [.. history];
        var search = new FakeSearch();
        var vm = new SearchViewModel(search, new FakeRoots(), new FakeExplorer(), a => a(), settings) { DebounceMilliseconds = 0 };
        return (vm, search, settings);
    }

    [Fact]
    public void HistoryGhost_IsSynchronous()
    {
        var (vm, _, _) = Make("ep6 bracket");
        vm.Query = "EP";
        Assert.Equal("6 bracket", vm.AutocompleteSuffix);
    }

    [Fact]
    public async Task NameGhost_AfterLookup()
    {
        var (vm, search, _) = Make();
        search.Names["zlut"] = "Žlutý.pdf";
        vm.Query = "pump zlut";
        await vm.AutocompleteTask;
        Assert.Equal("ý.pdf", vm.AutocompleteSuffix);
        Assert.True(vm.AcceptAutocomplete());
        Assert.Equal("pump Žlutý.pdf", vm.Query);
    }

    [Fact]
    public void Accept_ClearsSuffix()
    {
        var (vm, _, _) = Make("ep6 bracket");
        vm.Query = "ep";
        Assert.True(vm.AcceptAutocomplete());
        Assert.Equal("ep6 bracket", vm.Query);
        Assert.Equal(string.Empty, vm.AutocompleteSuffix);
        Assert.False(vm.AcceptAutocomplete());
    }

    [Fact]
    public void Ghost_KeptWhileTypingMatches()
    {
        var (vm, _, _) = Make("ep6 bracket");
        vm.Query = "e";
        Assert.Equal("p6 bracket", vm.AutocompleteSuffix);
        vm.Query = "ep6 b";
        Assert.Equal("racket", vm.AutocompleteSuffix);
        vm.Query = "ep6 x";
        Assert.Equal(string.Empty, vm.AutocompleteSuffix);
    }

    [Fact]
    public void Dismiss_HidesUntilQueryChanges()
    {
        var (vm, _, _) = Make("ep6 bracket");
        vm.Query = "ep";
        vm.DismissAutocomplete();
        Assert.Equal(string.Empty, vm.AutocompleteSuffix);
        Assert.False(vm.AcceptAutocomplete());
        vm.Query = "ep6";
        Assert.Equal(" bracket", vm.AutocompleteSuffix);
    }

    [Fact]
    public async Task Disabled_AlwaysEmpty_AndPersisted()
    {
        var (vm, search, settings) = Make("ep6 bracket");
        Assert.True(vm.AutocompleteEnabled);
        vm.Query = "ep";
        vm.AutocompleteEnabled = false;
        Assert.Equal(string.Empty, vm.AutocompleteSuffix);
        Assert.False(settings.Current.AutocompleteEnabled);
        search.Names["bat"] = "battery.dwg";
        vm.Query = "bat";
        await vm.AutocompleteTask;
        Assert.Equal(string.Empty, vm.AutocompleteSuffix);
        vm.Query = "e";
        Assert.Equal(string.Empty, vm.AutocompleteSuffix);
        Assert.Empty(search.Lookups);
    }

    [Fact]
    public async Task StaleLookup_IsDropped()
    {
        var (vm, search, _) = Make();
        search.Names["bat"] = "battery.dwg";
        search.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.Query = "bat";
        var stale = vm.AutocompleteTask;
        vm.Query = "bax";
        search.Gate.SetResult();
        await stale;
        await vm.AutocompleteTask;
        Assert.Equal(string.Empty, vm.AutocompleteSuffix);
    }

    [Fact]
    public async Task ExtensionValues_FromKnownExtensions()
    {
        var (vm, _, _) = Make();
        vm.Query = "ext:";
        await vm.AutocompleteTask; // first use loads the known extensions
        Assert.Equal("pdf", vm.AutocompleteSuffix);
        vm.Query = "ext:d";
        Assert.Equal("wg", vm.AutocompleteSuffix);
    }

    [Fact]
    public async Task LocationValues_FromRoots()
    {
        var (vm, _, _) = Make();
        await vm.RefreshScopesAsync();
        vm.Query = "in:te";
        Assert.Equal("am Photos", vm.AutocompleteSuffix);
        Assert.True(vm.AcceptAutocomplete());
        Assert.Equal("in:\"Team Photos\"", vm.Query);
    }

    [Fact]
    public async Task ExtensionValues_AppearWhenLoadFinishesAfterMoreTyping()
    {
        var (vm, search, _) = Make();
        search.ExtensionGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.Query = "ext:";
        var load = vm.AutocompleteTask;
        vm.Query = "ext:d";
        search.ExtensionGate.SetResult();
        await load;
        Assert.Equal("wg", vm.AutocompleteSuffix);
    }

    [Theory]
    [InlineData("Off")]
    [InlineData("Files")]
    public void HistoryOff_NoHistoryGhost(string mode)
    {
        var (vm, _, _) = MakeWithMode(mode, "ep6 bracket");
        vm.Query = "ep";
        Assert.Equal(string.Empty, vm.AutocompleteSuffix);
    }

    [Fact]
    public async Task NameLookup_HonoursTypedFilters()
    {
        var (vm, search, _) = Make();
        await vm.RefreshScopesAsync();
        vm.Query = "ext:dwg in:team bat";
        await vm.AutocompleteTask;
        Assert.Equal(1L, search.LastScope);
        Assert.Equal([".dwg"], search.LastExtensions);
    }

    // ---- No-results actions (0.1.19): each button shows only when its filter narrows the search ----

    [Fact]
    public async Task NoResultsActions_NothingToUndo_ByDefault()
    {
        var (vm, _, _) = Make();
        await vm.RefreshScopesAsync();
        vm.Query = "pump";
        Assert.False(vm.CanRemoveQueryFilters);
        Assert.False(vm.CanClearDateFilter);
        Assert.False(vm.CanClearFileTypeFilter);
        Assert.False(vm.CanSearchAllLocations);
    }

    [Fact]
    public void RemoveQueryFilters_KeepsTheText()
    {
        var (vm, _, _) = Make();
        vm.Query = "ext:dwg in:\"Team Photos\" pump";
        Assert.True(vm.CanRemoveQueryFilters);
        vm.RemoveQueryFilters();
        Assert.Equal("pump", vm.Query);
        Assert.False(vm.CanRemoveQueryFilters);
    }

    [Fact]
    public void ClearDateFilter_ResetsToAnyTime()
    {
        var (vm, _, _) = Make();
        vm.SelectedModifiedWithin = ModifiedWithin.Week;
        Assert.True(vm.CanClearDateFilter);
        vm.ClearDateFilter();
        Assert.Equal(ModifiedWithin.Any, vm.SelectedModifiedWithin);
        Assert.False(vm.CanClearDateFilter);
    }

    [Fact]
    public void ClearFileTypeFilter_ShowsAllTypes()
    {
        var (vm, _, _) = Make();
        vm.SetFileTypeFilter(SearchFileTypeFilter.Pdf);
        Assert.True(vm.CanClearFileTypeFilter);
        vm.ClearFileTypeFilter();
        Assert.Equal(SearchFileTypeFilter.All, vm.SelectedFileTypeFilter);
        Assert.False(vm.CanClearFileTypeFilter);
    }

    [Fact]
    public async Task SearchAllLocations_LeavesTheSingleLocation()
    {
        var (vm, _, _) = Make();
        await vm.RefreshScopesAsync();
        vm.SelectedScope = vm.ScopeOptions.First(s => s.RootId == 1);
        Assert.True(vm.CanSearchAllLocations);
        vm.SearchAllLocations();
        Assert.Null(vm.SelectedScope?.RootId);
        Assert.False(vm.CanSearchAllLocations);
    }
}
