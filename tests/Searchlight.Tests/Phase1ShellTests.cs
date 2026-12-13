using Searchlight.Core.Models;
using Searchlight.Core.Services;
using Searchlight.Core.ViewModels;

namespace Searchlight.Tests;

public class Phase1ShellTests
{
    [Fact]
    public async Task SearchViewModel_GlobalSearchUsesEnabledRootsOnly_AndTemporaryScopeDoesNotMutateEnabled()
    {
        var rootService = new MockSearchRootService();
        var searchService = new MockLocalSearchService(rootService);
        var explorer = new NoOpExplorerService();
        var vm = new SearchViewModel(searchService, rootService, explorer)
        {
            DebounceMilliseconds = 0
        };

        await vm.InitializeAsync();
        Assert.Empty(vm.Results); // Empty query shows no results until user types

        vm.Query = "006.0000.00231";
        await vm.ExecuteSearchImmediateAsync();
        Assert.True(vm.Results.Count >= 2);
        Assert.Contains(vm.Results, r => r.RootId == 1);
        Assert.Contains(vm.Results, r => r.RootId == 2);

        // Disable Root 2 (CAD Drawings): global search must exclude Root 2 without deleting its index
        await rootService.SetRootEnabledAsync(2, false);
        await vm.ExecuteSearchImmediateAsync();
        Assert.All(vm.Results, r => Assert.Equal(1, r.RootId));

        // Temporarily scope to Root 2: should return Root 2 local index items without changing Root 2's Enabled state
        var root2Scope = vm.ScopeOptions.First(s => s.RootId == 2);
        vm.SelectedScope = root2Scope;
        await vm.ExecuteSearchImmediateAsync();
        Assert.NotEmpty(vm.Results);
        Assert.All(vm.Results, r => Assert.Equal(2, r.RootId));

        var enabledRootsAfterTemporaryScope = await rootService.GetEnabledRootsAsync();
        Assert.Single(enabledRootsAfterTemporaryScope);
        Assert.Equal(1, enabledRootsAfterTemporaryScope[0].Id);
    }

    [Fact]
    public async Task SearchViewModel_KeyboardNavigation_AndPresentationModeToggle_Work()
    {
        var rootService = new MockSearchRootService();
        var searchService = new MockLocalSearchService(rootService);
        var explorer = new NoOpExplorerService();
        var vm = new SearchViewModel(searchService, rootService, explorer)
        {
            DebounceMilliseconds = 0
        };

        await vm.InitializeAsync();
        vm.Query = "006.0000.00231";
        await vm.ExecuteSearchImmediateAsync();
        var first = vm.Results[0];
        var second = vm.Results[1];

        Assert.Same(first, vm.SelectedResult);

        vm.MoveSelectionDown();
        Assert.Same(second, vm.SelectedResult);

        vm.MoveSelectionUp();
        Assert.Same(first, vm.SelectedResult);

        Assert.Equal(PresentationMode.Windows11Launcher, vm.CurrentPresentationMode);
        vm.TogglePresentationMode();
        Assert.Equal(PresentationMode.RightDrawer, vm.CurrentPresentationMode);
    }

    [Fact]
    public void ExplorerService_BuildsCorrectUncArguments_ForFolderAndFile()
    {
        var folderArgs = ExplorerService.BuildExplorerArguments(@"\\server\company\PHOTOS\006.0000.00231-367", isDirectory: true);
        var fileArgs = ExplorerService.BuildExplorerArguments(@"\\server\company\SALES\CAD\PUBLIC\DRAWINGS\006.0000.00231.pdf", isDirectory: false);

        Assert.Equal("\"\\\\server\\company\\PHOTOS\\006.0000.00231-367\"", folderArgs);
        Assert.Equal("/select,\"\\\\server\\company\\SALES\\CAD\\PUBLIC\\DRAWINGS\\006.0000.00231.pdf\"", fileArgs);
    }

    [Fact]
    public async Task SingleInstanceService_AcquiresPrimaryAndNotifiesActivation()
    {
        var uniqueId = Guid.NewGuid().ToString("N");
        var mutexName = $@"Local\Searchlight_TestMutex_{uniqueId}";
        var pipeName = $"Searchlight_TestPipe_{uniqueId}";

        using var primary = new SingleInstanceService(mutexName, pipeName);
        using var secondary = new SingleInstanceService(mutexName, pipeName);

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        primary.SecondInstanceActivated += (_, _) => tcs.TrySetResult(true);

        Assert.True(primary.TryAcquirePrimaryInstance());
        Assert.False(secondary.TryAcquirePrimaryInstance());

        await secondary.NotifyPrimaryInstanceAsync();
        var activated = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(activated);
    }

    private sealed class NoOpExplorerService : IExplorerService
    {
        public SearchResult? LastOpened { get; private set; }
        public bool OpenResult(SearchResult result) { LastOpened = result; return true; }
        public bool RevealInExplorer(SearchResult result) { LastOpened = result; return true; }
        public bool OpenWithDefaultAssociation(SearchResult result) { LastOpened = result; return true; }
        public bool ShowProperties(SearchResult result) { LastOpened = result; return true; }
    }
}
