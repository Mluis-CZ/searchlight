using Searchlight.Core.Models;
using Searchlight.Core.Services;
using Searchlight.Core.ViewModels;

namespace Searchlight.Tests;

public sealed class Phase3MultipleRootsTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public Phase3MultipleRootsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "Searchlight_Phase3Tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "index.db");
    }

    [Fact]
    public async Task RootManagement_AddEditRemove_UpdatesLauncherScopes_AndPreservesSourceFiles()
    {
        var indexRepo = new SQLiteIndexRepository(_dbPath);
        var searchRepo = new SearchRepository(_dbPath);
        var rootService = new SearchRootService(indexRepo);
        var searchService = new SearchService(searchRepo, rootService);
        var explorer = new NoOpExplorerService();

        await indexRepo.InitializeAsync();

        var searchVm = new SearchViewModel(searchService, rootService, explorer)
        {
            DebounceMilliseconds = 0
        };
        var rootVm = new RootManagementViewModel(rootService);

        await searchVm.InitializeAsync();
        await rootVm.LoadRootsAsync();

        Assert.Equal(2, rootVm.Roots.Count);
        Assert.Equal(3, searchVm.ScopeOptions.Count); // All enabled + 2 initial roots

        // Create a real local directory with a real file to verify RemoveRoot never deletes source files
        var simulatedShareDir = Path.Combine(_tempDir, "EngineeringShare");
        Directory.CreateDirectory(simulatedShareDir);
        var sourceFilePath = Path.Combine(simulatedShareDir, "motor_spec_999.pdf");
        await File.WriteAllTextAsync(sourceFilePath, "engineering-spec");

        // Add third root via RootManagementViewModel
        rootVm.BeginAddRoot();
        rootVm.EditorName = "Engineering";
        rootVm.EditorPath = simulatedShareDir + "\\";
        await rootVm.SaveRootAsync();

        Assert.Equal(3, rootVm.Roots.Count);
        var addedRoot = rootVm.Roots.Single(r => r.Name == "Engineering");
        Assert.Equal(simulatedShareDir, addedRoot.Path);
        Assert.Equal(4, searchVm.ScopeOptions.Count);

        // Index 1 item for the added root and verify IndexedItemCount is reported in RootManagementViewModel
        await indexRepo.UpsertBatchAsync(
        [
            new FileIndexEntry
            {
                RootId = addedRoot.Id,
                Name = "motor_spec_999.pdf",
                FullPath = sourceFilePath,
                ParentPath = simulatedShareDir,
                IsDirectory = false,
                Extension = ".pdf",
                Size = 16
            }
        ]);

        await rootVm.LoadRootsAsync();
        var reloadedRoot = rootVm.Roots.Single(r => r.Id == addedRoot.Id);
        Assert.Equal(1, reloadedRoot.IndexedItemCount);

        // Edit the third root's display name
        rootVm.BeginEditRoot(reloadedRoot);
        rootVm.EditorName = "Engineering Archive";
        await rootVm.SaveRootAsync();

        Assert.Contains(rootVm.Roots, r => r.Id == addedRoot.Id && r.Name == "Engineering Archive");
        Assert.Contains(searchVm.ScopeOptions, s => s.RootId == addedRoot.Id && s.DisplayName == "Engineering Archive");

        // Remove the third root: must delete local DB configuration & index records, NEVER source files
        await rootVm.RemoveRootAsync(reloadedRoot);

        Assert.Equal(2, rootVm.Roots.Count);
        Assert.Equal(0, await indexRepo.GetIndexedItemCountAsync(addedRoot.Id));
        Assert.True(File.Exists(sourceFilePath), "Removing a root must NEVER delete source files on disk/network.");
    }

    [Fact]
    public async Task TestRootAccessibility_WhenUnavailable_MarksUnavailable_AndPreservesLocalIndex()
    {
        var indexRepo = new SQLiteIndexRepository(_dbPath);
        var searchRepo = new SearchRepository(_dbPath);

        bool simulateNetworkOnline = false;
        var rootService = new SearchRootService(indexRepo, _ => simulateNetworkOnline);
        var searchService = new SearchService(searchRepo, rootService);

        await indexRepo.InitializeAsync();
        await indexRepo.UpsertBatchAsync(
        [
            new FileIndexEntry
            {
                RootId = 2,
                Name = "006.0000.00231.pdf",
                FullPath = @"\\server\company\SALES\CAD\PUBLIC\DRAWINGS\006.0000.00231.pdf",
                ParentPath = @"\\server\company\SALES\CAD\PUBLIC\DRAWINGS",
                IsDirectory = false,
                Extension = ".pdf"
            }
        ]);

        var rootVm = new RootManagementViewModel(rootService);
        await rootVm.LoadRootsAsync();
        var cadRoot = rootVm.Roots.Single(r => r.Id == 2);

        // Simulate network outage during accessibility test
        await rootVm.TestRootAsync(cadRoot);

        var updatedRoot = rootVm.Roots.Single(r => r.Id == 2);
        Assert.Equal(SearchRootStatus.Unavailable, updatedRoot.Status);
        Assert.Equal("⚠ Unavailable", updatedRoot.StatusDisplay);
        Assert.NotNull(updatedRoot.ErrorMessage);
        Assert.Equal(1, updatedRoot.IndexedItemCount);

        // Unavailable root must still return locally indexed results! (Spec Section 19)
        var resultsDuringOutage = await searchService.SearchAsync("006.0000.00231");
        Assert.Single(resultsDuringOutage);

        // Simulate network recovery
        simulateNetworkOnline = true;
        await rootVm.TestRootAsync(updatedRoot);

        var recoveredRoot = rootVm.Roots.Single(r => r.Id == 2);
        Assert.Equal(SearchRootStatus.Ready, recoveredRoot.Status);
        Assert.Equal("✓ Ready", recoveredRoot.StatusDisplay);
        Assert.Null(recoveredRoot.ErrorMessage);
    }

    private sealed class NoOpExplorerService : IExplorerService
    {
        public bool OpenResult(SearchResult result) => true;

        public bool RevealInExplorer(SearchResult result) => true;

        public bool OpenWithDefaultAssociation(SearchResult result) => true;

        public bool ShowProperties(SearchResult result) => true;
    }

    public void Dispose()
    {
        try
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }
}
