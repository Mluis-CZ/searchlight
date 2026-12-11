using Searchlight.Core.Models;
using Searchlight.Core.Services;
using Searchlight.Core.ViewModels;

namespace Searchlight.Tests;

public sealed class Phase8VisualPolishAndDoDTests
{
    [Fact]
    public void SearchResult_UsefulParentPath_CompactsLongUncPath_WhilePreservingFullPath()
    {
        var longUncParent = @"\\server\company\SALES\CAD\PUBLIC\DRAWINGS\Engineering\2026\Quotations\Frames";
        var result = new SearchResult
        {
            Id = 10,
            Name = "frame_drawing_ABC.dwg",
            FullPath = $@"{longUncParent}\frame_drawing_ABC.dwg",
            ParentPath = longUncParent,
            RootId = 2,
            RootName = "CAD Drawings",
            IsDirectory = false,
            Extension = ".dwg",
            Size = 2_048_000
        };

        Assert.Equal($@"{longUncParent}\frame_drawing_ABC.dwg", result.FullPath);
        Assert.StartsWith(@"\\server\…\", result.UsefulParentPath);
        Assert.EndsWith(@"Quotations\Frames", result.UsefulParentPath);
        Assert.True(result.UsefulParentPath.Length < longUncParent.Length);
        Assert.Equal("DWG", result.TypeBadge);
    }

    [Fact]
    public async Task SearchViewModel_PresentationModeRadioFlags_AndCtrlNumberRootShortcuts_Work()
    {
        var rootService = new MockSearchRootService();
        var searchService = new MockLocalSearchService(rootService);
        var vm = new SearchViewModel(searchService, rootService, new NoOpExplorerService())
        {
            DebounceMilliseconds = 0
        };

        await vm.InitializeAsync();

        // Default presentation is Windows 11 Launcher
        Assert.True(vm.IsWindows11LauncherMode);
        Assert.False(vm.IsRightDrawerMode);

        // Switch to Right Drawer via SetPresentationMode (used by Settings radio buttons)
        vm.SetPresentationMode(PresentationMode.RightDrawer);
        Assert.False(vm.IsWindows11LauncherMode);
        Assert.True(vm.IsRightDrawerMode);

        // Ctrl + 1 selects Root 1 (Team Photos), Ctrl + 2 selects Root 2 (CAD Drawings), Ctrl + 0 selects All enabled locations
        vm.SelectScopeByShortcutIndex(1);
        Assert.Equal(1, vm.SelectedScope.RootId);

        vm.SelectScopeByShortcutIndex(2);
        Assert.Equal(2, vm.SelectedScope.RootId);

        vm.SelectScopeByShortcutIndex(0);
        Assert.Null(vm.SelectedScope.RootId);
        Assert.True(vm.SelectedScope.IsAllEnabledLocations);

        // Search for non-existent item sets HasNoResults = true
        vm.Query = "non_existent_part_99999999";
        await vm.ExecuteSearchImmediateAsync();
        Assert.True(vm.HasNoResults);
    }

    [Fact]
    public async Task CompanionPanel_FileTypeFilters_PerRootAndGlobalExclusions_AndFts5Optimize_Work()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "Searchlight_Phase8Companion_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "index.db");

        try
        {
            var indexRepo = new SQLiteIndexRepository(dbPath);
            var searchRepo = new SearchRepository(dbPath);
            var rootService = new SearchRootService(indexRepo);
            var searchService = new SearchService(searchRepo, rootService);
            var scanner = new FileScanner();
            var coordinator = new IndexingCoordinator(indexRepo, rootService, scanner);

            await indexRepo.InitializeAsync();

            var shareDir = Path.Combine(tempDir, "Share");
            var partFolder = Path.Combine(shareDir, "006.0000.00232-367");
            Directory.CreateDirectory(partFolder);

            await File.WriteAllBytesAsync(Path.Combine(partFolder, "006.0000.00232-367.jpg"), [1, 2, 3]);
            await File.WriteAllBytesAsync(Path.Combine(partFolder, "_med_006.0000.00232-367.jpg"), [1, 2, 3]);
            await File.WriteAllBytesAsync(Path.Combine(partFolder, "_sml_006.0000.00232-367.jpg"), [1, 2, 3]);
            await File.WriteAllBytesAsync(Path.Combine(partFolder, "006.0000.00232-367.xmp"), [1, 2, 3]);
            await File.WriteAllBytesAsync(Path.Combine(partFolder, "006.0000.00232-367.pdf"), [1, 2, 3]);
            await File.WriteAllBytesAsync(Path.Combine(partFolder, "006.0000.00232-367.dwg"), [1, 2, 3]);
            await File.WriteAllBytesAsync(Path.Combine(partFolder, "006.0000.00232-367.bak"), [1, 2, 3]);

            // Add location with per-location exclusions for .bak
            var root = await rootService.AddRootAsync("Test Share", shareDir, excludedExtensions: ".bak", excludedPrefixes: "");
            await coordinator.StartInitialScanAsync(root.Id);

            var allMatches = await searchService.SearchAsync("006.0000.00232", root.Id);
            // .bak was excluded at scan time -> 1 folder + 6 files = 7 items
            Assert.Equal(7, allMatches.Count);
            Assert.DoesNotContain(allMatches, r => r.Extension == ".bak");

            // Filter by PDF only
            searchService.FileTypeFilter = SearchFileTypeFilter.Pdf;
            var pdfMatches = await searchService.SearchAsync("006.0000.00232", root.Id);
            Assert.Single(pdfMatches);
            Assert.Equal(".pdf", pdfMatches[0].Extension);

            // Filter by CAD/DWG + Photos + PDF multi-select combination
            searchService.FileTypeFilter = SearchFileTypeFilter.CadDrawings | SearchFileTypeFilter.Pdf;
            var multiMatches = await searchService.SearchAsync("006.0000.00232", root.Id);
            Assert.Equal(2, multiMatches.Count);
            Assert.Contains(multiMatches, r => r.Extension == ".dwg");
            Assert.Contains(multiMatches, r => r.Extension == ".pdf");

            // Filter by Folders only
            searchService.FileTypeFilter = SearchFileTypeFilter.FoldersOnly;
            var folderMatches = await searchService.SearchAsync("006.0000.00232", root.Id);
            Assert.Single(folderMatches);
            Assert.True(folderMatches[0].IsDirectory);

            // Reset to All items, then apply global exclusions for .xmp and _med_/_sml_
            searchService.FileTypeFilter = SearchFileTypeFilter.All;
            searchService.GlobalExcludedExtensions = ".xmp";
            searchService.GlobalExcludedPrefixes = "_med_, _sml_";

            var cleanMatches = await searchService.SearchAsync("006.0000.00232", root.Id);
            // Only the folder + real .jpg + .pdf + .dwg remain (4 items)
            Assert.Equal(4, cleanMatches.Count);
            Assert.DoesNotContain(cleanMatches, r => r.Name.StartsWith("_med_") || r.Name.StartsWith("_sml_") || r.Extension == ".xmp");

            // Optimize FTS5 index
            var (totalItems, sizeMb) = await indexRepo.OptimizeIndexAsync();
            Assert.Equal(7, totalItems);
            Assert.True(sizeMb > 0);
        }
        finally
        {
            try
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private sealed class NoOpExplorerService : IExplorerService
    {
        public bool OpenResult(SearchResult result) => true;
        public bool RevealInExplorer(SearchResult result) => true;
        public bool OpenWithDefaultAssociation(SearchResult result) => true;
        public bool ShowProperties(SearchResult result) => true;
    }
}
