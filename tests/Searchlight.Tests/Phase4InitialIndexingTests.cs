using Searchlight.Core.Models;
using Searchlight.Core.Services;

namespace Searchlight.Tests;

public sealed class Phase4InitialIndexingTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public Phase4InitialIndexingTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "Searchlight_Phase4Tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "index.db");
    }

    [Fact]
    public async Task FileScanner_And_IndexingCoordinator_BatchScanFoldersAndFiles_AndReportProgress()
    {
        var indexRepo = new SQLiteIndexRepository(_dbPath);
        var searchRepo = new SearchRepository(_dbPath);
        var rootService = new SearchRootService(indexRepo);
        var searchService = new SearchService(searchRepo, rootService);
        var scanner = new FileScanner();

        // Use a small batch size (10) to verify multi-batch transactional writes and progress callbacks
        var coordinator = new IndexingCoordinator(indexRepo, rootService, scanner, batchSize: 10);

        await indexRepo.InitializeAsync();

        var rootDir = Path.Combine(_tempDir, "PHOTOS_SHARE");
        Directory.CreateDirectory(rootDir);

        var subFolder1 = Path.Combine(rootDir, "006.0000.00231-367");
        var subFolder2 = Path.Combine(rootDir, "004.0247.00154B4-383 Rozdíl barvy");
        Directory.CreateDirectory(subFolder1);
        Directory.CreateDirectory(subFolder2);

        for (int i = 1; i <= 25; i++)
        {
            var filePath = Path.Combine(subFolder1, $"photo_{i:D3}.jpg");
            await File.WriteAllBytesAsync(filePath, [1, 2, 3, 4]);
        }

        var dwgFile = Path.Combine(subFolder2, "frame_drawing_ABC.dwg");
        await File.WriteAllBytesAsync(dwgFile, [10, 20, 30]);

        var customRoot = await rootService.AddRootAsync("Local Test Share", rootDir);

        var progressEvents = new List<IndexingProgressEventArgs>();
        coordinator.IndexingProgressChanged += (_, e) => progressEvents.Add(e);

        await coordinator.StartInitialScanAsync(customRoot.Id);

        // 2 subdirectories + 26 files = 28 indexed entries
        var count = await indexRepo.GetIndexedItemCountAsync(customRoot.Id);
        Assert.Equal(28, count);

        Assert.NotEmpty(progressEvents);
        Assert.Contains(progressEvents, e => e.Status == SearchRootStatus.Scanning && e.ProcessedItems == 10);
        Assert.Contains(progressEvents, e => e.Status == SearchRootStatus.Scanning && e.ProcessedItems == 20);
        Assert.Contains(progressEvents, e => e.Status == SearchRootStatus.Ready && e.ProcessedItems == 28);

        var folderResults = await searchService.SearchAsync("006.0000.00231", customRoot.Id);
        Assert.Contains(folderResults, r => r.IsDirectory && r.Name == "006.0000.00231-367");

        var dwgResults = await searchService.SearchAsync("frame_drawing_ABC", customRoot.Id);
        Assert.Single(dwgResults);
        Assert.Equal(".dwg", dwgResults[0].Extension);
        Assert.Equal(3, dwgResults[0].Size);
    }

    [Fact]
    public async Task AlreadyIndexedRoot_RemainsSearchable_WhileAnotherRootIsScanning_OrUnavailable()
    {
        var indexRepo = new SQLiteIndexRepository(_dbPath);
        var searchRepo = new SearchRepository(_dbPath);
        var rootService = new SearchRootService(indexRepo);
        var searchService = new SearchService(searchRepo, rootService);
        var scanner = new FileScanner();
        var coordinator = new IndexingCoordinator(indexRepo, rootService, scanner, batchSize: 50);

        await indexRepo.InitializeAsync();

        // Root 1 already has indexed items
        await indexRepo.UpsertBatchAsync(
        [
            new FileIndexEntry
            {
                RootId = 1,
                Name = "006.0000.00231-367",
                FullPath = @"\\server\company\PHOTOS\006.0000.00231-367",
                ParentPath = @"\\server\company\PHOTOS",
                IsDirectory = true
            }
        ]);

        // Root 2 points to an unreachable UNC path; scanning Root 2 must mark Root 2 Unavailable without breaking Root 1 search
        await coordinator.StartInitialScanAsync(2);

        var roots = await rootService.GetAllRootsAsync();
        var root2 = roots.Single(r => r.Id == 2);
        Assert.Equal(SearchRootStatus.Unavailable, root2.Status);

        var searchResults = await searchService.SearchAsync("006.0000.00231");
        Assert.Single(searchResults);
        Assert.Equal(1, searchResults[0].RootId);
    }

    [Fact]
    public async Task FileScanner_IndexesOfflineHiddenAndPrefixedPartNumberFiles_AndFindsThemByPartNumber()
    {
        var indexRepo = new SQLiteIndexRepository(_dbPath);
        var searchRepo = new SearchRepository(_dbPath);
        var rootService = new SearchRootService(indexRepo);
        var searchService = new SearchService(searchRepo, rootService);
        var scanner = new FileScanner();
        var coordinator = new IndexingCoordinator(indexRepo, rootService, scanner, batchSize: 100);

        await indexRepo.InitializeAsync();

        var rootDir = Path.Combine(_tempDir, "COMPANY_SHARE");
        var photoFolder = Path.Combine(rootDir, "006.0000.00232-367");
        var drawingFolder = Path.Combine(rootDir, "016 Carrier");
        Directory.CreateDirectory(photoFolder);
        Directory.CreateDirectory(drawingFolder);

        var medPhoto = Path.Combine(photoFolder, "_med_006.0000.00232-367 RS ACC,fDT,ID8,07OD12,69 01.jpg");
        var smlPhoto = Path.Combine(photoFolder, "_sml_006.0000.00232-367 RS ACC,fDT,ID8,07OD12,69 01.jpg");
        var fullPhoto = Path.Combine(photoFolder, "006.0000.00232-367 RS ACC,fDT,ID8,07OD12,69 01.jpg");
        var xmpSidecar = Path.Combine(photoFolder, "006.0000.00232-367 RS ACC,fDT,ID8,07OD12,69 01.xmp");
        var drawingPdf = Path.Combine(drawingFolder, "016.3022.00030-423.pdf");

        await File.WriteAllBytesAsync(medPhoto, new byte[128]);
        await File.WriteAllBytesAsync(smlPhoto, new byte[128]);
        await File.WriteAllBytesAsync(fullPhoto, new byte[128]);
        await File.WriteAllBytesAsync(xmpSidecar, new byte[32]);
        await File.WriteAllBytesAsync(drawingPdf, new byte[256]);

        // Simulate tiered/offline/read-only/hidden/system attributes common on Windows File Servers
        File.SetAttributes(drawingFolder, FileAttributes.Directory | FileAttributes.System | FileAttributes.ReadOnly);
        File.SetAttributes(medPhoto, FileAttributes.Archive | FileAttributes.Offline | FileAttributes.System);
        File.SetAttributes(drawingPdf, FileAttributes.Archive | FileAttributes.ReadOnly | FileAttributes.Offline);

        var customRoot = await rootService.AddRootAsync("Company Share", rootDir);
        await coordinator.StartInitialScanAsync(customRoot.Id);

        var photoMatches = await searchService.SearchAsync("006.0000.00232-367 RS", customRoot.Id);
        Assert.Equal(4, photoMatches.Count);

        var drawingMatches = await searchService.SearchAsync("016.3022", customRoot.Id);
        Assert.Contains(drawingMatches, r => r.Name == "016.3022.00030-423.pdf");

        // Mid-token / trailing part number segment search ("232-367" inside "00232-367")
        var trailingMatches = await searchService.SearchAsync("232-367", customRoot.Id);
        Assert.True(trailingMatches.Count >= 4);

        // Test when parent folder does NOT contain the part number, only the _med_ / _sml_ filename does
        var flatFolder = Path.Combine(rootDir, "FlatFolder");
        Directory.CreateDirectory(flatFolder);
        var flatMed = Path.Combine(flatFolder, "_med_999.8888.77777-111 RS.jpg");
        var flatNormal = Path.Combine(flatFolder, "999.8888.77777-111 RS.xmp");
        await File.WriteAllBytesAsync(flatMed, new byte[64]);
        await File.WriteAllBytesAsync(flatNormal, new byte[64]);
        await coordinator.SynchronizeRootAsync(customRoot.Id);

        var flatMatches = await searchService.SearchAsync("999.8888.77777", customRoot.Id);
        Assert.Equal(2, flatMatches.Count);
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
