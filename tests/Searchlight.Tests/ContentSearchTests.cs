using System.IO.Compression;
using System.Text;
using Searchlight.Core.Content;
using Searchlight.Core.Models;
using Searchlight.Core.Search;
using Searchlight.Core.Services;
using UglyToad.PdfPig.Writer;

namespace Searchlight.Tests;

/// <summary>Search inside files: extraction, background indexing, search hits, and cleanup.</summary>
public sealed class ContentSearchTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public ContentSearchTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "Searchlight_ContentTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "index.db");
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // ---- Extraction ----

    [Fact]
    public void Extract_Docx_JoinsRunsAndSeparatesParagraphs()
    {
        var bytes = Zip(("word/document.xml",
            """<?xml version="1.0"?><w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>Hydraulic</w:t></w:r><w:r><w:t xml:space="preserve"> pump</w:t></w:r></w:p><w:p><w:r><w:t>Výkres</w:t></w:r></w:p></w:body></w:document>"""));

        var text = ContentTextExtractor.Normalize(ContentTextExtractor.ExtractFromBytes(bytes, ".docx"));

        Assert.Equal("Hydraulic pump Výkres", text);
    }

    [Fact]
    public void Extract_Xlsx_ReadsSharedAndInlineStrings()
    {
        var bytes = Zip(
            ("xl/sharedStrings.xml", """<sst xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><si><t>Part number</t></si><si><t>PN016</t></si></sst>"""),
            ("xl/worksheets/sheet1.xml", """<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData><row><c t="inlineStr"><is><t>Gearbox</t></is></c></row></sheetData></worksheet>"""));

        var text = ContentTextExtractor.Normalize(ContentTextExtractor.ExtractFromBytes(bytes, ".xlsx"));

        Assert.Contains("Part number", text);
        Assert.Contains("PN016", text);
        Assert.Contains("Gearbox", text);
    }

    [Fact]
    public void Extract_Pdf_ReadsWords()
    {
        var text = ContentTextExtractor.Normalize(ContentTextExtractor.ExtractFromBytes(MakePdf("Torque wrench calibration"), ".pdf"));

        Assert.Contains("Torque", text);
        Assert.Contains("calibration", text);
    }

    [Fact]
    public void Extract_PlainText_FallsBackToWindows1250ForCzech()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var bytes = Encoding.GetEncoding(1250).GetBytes("Příruba šroub");

        Assert.Equal("Příruba šroub", ContentTextExtractor.ExtractFromBytes(bytes, ".txt"));
    }

    [Fact]
    public void Extract_TooLarge_IsNotRead()
    {
        var result = ContentTextExtractor.Extract(Path.Combine(_tempDir, "missing.pdf"), ".pdf", ContentTextExtractor.MaxPdfBytes + 1);

        Assert.Equal(ContentStatus.TooLarge, result.Status);
    }

    [Fact]
    public void Extract_CorruptFile_IsFailedNotThrown()
    {
        var path = Path.Combine(_tempDir, "broken.docx");
        File.WriteAllBytes(path, [1, 2, 3, 4]);

        Assert.Equal(ContentStatus.Failed, ContentTextExtractor.Extract(path, ".docx", 4).Status);
    }

    [Fact]
    public void Extract_MissingFile_Throws_SoTheIndexerCanDecide()
    {
        Assert.Throws<FileNotFoundException>(() => ContentTextExtractor.Extract(Path.Combine(_tempDir, "gone.txt"), ".txt", 10));
    }

    // ---- Defaults and query syntax ----

    [Theory]
    [InlineData(@"\\server\company\PHOTOS", false)]
    [InlineData("//server/company", false)]
    [InlineData(@"C:\Projects", true)]
    [InlineData(@"E:\Documents", true)]
    [InlineData("", false)]
    public void DefaultIndexContent_LocalYes_NetworkNo(string path, bool expected) =>
        Assert.Equal(expected, SearchRoot.DefaultIndexContentFor(path));

    [Fact]
    public void TextKeyword_MeansContentOnly()
    {
        var q = SearchQuery.Parse("text:invoice 2024 ext:pdf");

        Assert.True(q.ContentOnly);
        Assert.Equal("invoice 2024", q.Text);
        Assert.Equal([".pdf"], q.Extensions);
        Assert.False(SearchQuery.Parse("invoice").ContentOnly);
    }

    // ---- End to end ----

    [Fact]
    public async Task ContentIndexing_FindsFilesByText_WithSnippet_AndKeepsNamesFirst()
    {
        var (repo, searchService, coordinator, indexer, root, calls) = await SetUpAsync();
        var share = root.Path;
        await File.WriteAllTextAsync(Path.Combine(share, "notes.txt"), "The hydraulic pump needs a new seal kit.");
        await File.WriteAllTextAsync(Path.Combine(share, "pump-manual.txt"), "Operating instructions.");
        await File.WriteAllTextAsync(Path.Combine(share, "other.txt"), "Nothing relevant here.");
        await coordinator.StartInitialScanAsync(root.Id);
        root = (await repo.GetRootByIdAsync(root.Id))!;

        Assert.Equal(3, await indexer.RunRootAsync(root, CancellationToken.None));

        var results = await searchService.SearchAsync("pump");
        Assert.Equal(["pump-manual.txt", "notes.txt"], results.Select(r => r.Name));
        Assert.False(results[0].IsContentMatch);
        Assert.True(results[1].IsContentMatch);
        Assert.Contains("pump", results[1].ContentSnippet);

        var textOnly = await searchService.SearchAsync("text:pump");
        Assert.Equal(["notes.txt"], textOnly.Select(r => r.Name));

        searchService.SearchFileContents = false;
        Assert.Equal(["pump-manual.txt"], (await searchService.SearchAsync("pump")).Select(r => r.Name));

        // Nothing pending any more: an unchanged file is never read twice
        calls.Clear();
        Assert.Equal(0, await indexer.RunRootAsync(root, CancellationToken.None));
        Assert.Empty(calls);
        coordinator.Dispose();
    }

    [Fact]
    public async Task ChangedFile_IsReadAgain_DeletedFile_DropsOut_RebuildKeepsText()
    {
        var (repo, searchService, coordinator, indexer, root, calls) = await SetUpAsync();
        var notes = Path.Combine(root.Path, "notes.txt");
        var keep = Path.Combine(root.Path, "keep.txt");
        await File.WriteAllTextAsync(notes, "flange drawing");
        await File.WriteAllTextAsync(keep, "gasket list");
        await coordinator.StartInitialScanAsync(root.Id);
        root = (await repo.GetRootByIdAsync(root.Id))!;
        await indexer.RunRootAsync(root, CancellationToken.None);

        // Changed: new text replaces the old
        await File.WriteAllTextAsync(notes, "bearing housing revision");
        File.SetLastWriteTimeUtc(notes, DateTime.UtcNow.AddMinutes(5));
        await coordinator.SynchronizeRootAsync(root.Id);
        calls.Clear();
        Assert.Equal(1, await indexer.RunRootAsync(root, CancellationToken.None));
        Assert.Equal([notes], calls);
        Assert.Empty(await searchService.SearchAsync("text:flange"));
        Assert.Single(await searchService.SearchAsync("text:bearing"));

        // Rebuild re-inserts every row with new ids: text is keyed by path, so nothing is read again
        await coordinator.RebuildRootIndexAsync(root.Id);
        calls.Clear();
        Assert.Equal(0, await indexer.RunRootAsync(root, CancellationToken.None));
        Assert.Single(await searchService.SearchAsync("text:gasket"));

        // Deleted: gone from results at once (join), and purged from the text index
        File.Delete(notes);
        await coordinator.SynchronizeRootAsync(root.Id);
        Assert.Empty(await searchService.SearchAsync("text:bearing"));
        Assert.Equal(1, await repo.PurgeOrphanContentAsync());

        // Location removed: its text goes with it
        await repo.DeleteRootAndIndexAsync(root.Id);
        Assert.Equal(0, await repo.GetIndexedContentCountAsync());
        coordinator.Dispose();
    }

    [Fact]
    public async Task UnreachableFile_PausesThePass_WithoutMarkingAnything()
    {
        var repo = new SQLiteIndexRepository(_dbPath);
        await repo.InitializeAsync();
        var share = Path.Combine(_tempDir, "share");
        Directory.CreateDirectory(share);
        await File.WriteAllTextAsync(Path.Combine(share, "a.txt"), "alpha");
        var root = await repo.InsertRootAsync(new SearchRoot { Name = "Share", Path = share, IndexContent = true });
        using var coordinator = new IndexingCoordinator(repo, new SearchRootService(repo), new FileScanner());
        await coordinator.StartInitialScanAsync(root.Id);

        using var indexer = new ContentIndexer(repo, extract: (_, _, _, _) => throw new IOException("The network path was not found."), startWorker: false);
        Assert.Equal(0, await indexer.RunRootAsync(root, CancellationToken.None));

        var pending = await repo.GetPendingContentAsync(root.Id, ContentTextExtractor.SupportedExtensions, 10);
        Assert.Single(pending); // still waiting for the share to come back
    }

    [Fact]
    public async Task TextIndexingOff_ForALocation_ReadsNothing()
    {
        var repo = new SQLiteIndexRepository(_dbPath);
        await repo.InitializeAsync();
        var root = new SearchRoot { Name = "Off", Path = _tempDir, IndexContent = false };
        var calls = 0;
        using var indexer = new ContentIndexer(repo, extract: (_, _, _, _) => { calls++; return ExtractedContent.Empty(ContentStatus.NoText); }, startWorker: false);

        Assert.Equal(0, await indexer.RunRootAsync(root, CancellationToken.None));
        Assert.Equal(0, calls);
    }

    private async Task<(SQLiteIndexRepository Repo, SearchService Search, IndexingCoordinator Coordinator, ContentIndexer Indexer, SearchRoot Root, List<string> Calls)> SetUpAsync()
    {
        var repo = new SQLiteIndexRepository(_dbPath);
        await repo.InitializeAsync();
        var share = Path.Combine(_tempDir, "share");
        Directory.CreateDirectory(share);
        foreach (var seeded in await repo.GetRootsAsync())
        {
            await repo.SetRootEnabledAsync(seeded.Id, false); // default UNC roots are unreachable here
        }
        var root = await repo.InsertRootAsync(new SearchRoot { Name = "Docs", Path = share, IndexContent = true });
        var rootService = new SearchRootService(repo);
        var calls = new List<string>();
        var indexer = new ContentIndexer(repo, extract: (path, ext, size, ct) =>
        {
            calls.Add(path);
            return ContentTextExtractor.Extract(path, ext, size, ct);
        }, startWorker: false);
        var coordinator = new IndexingCoordinator(repo, rootService, new FileScanner(), batchSize: 50);
        var search = new SearchService(new SearchRepository(_dbPath), rootService);
        return (repo, search, coordinator, indexer, root, calls);
    }

    private static byte[] Zip(params (string Name, string Xml)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, xml) in entries)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
                writer.Write(xml);
            }
        }
        return ms.ToArray();
    }

    private static byte[] MakePdf(string text)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(UglyToad.PdfPig.Fonts.Standard14Fonts.Standard14Font.Helvetica);
        var page = builder.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
        page.AddText(text, 12, new UglyToad.PdfPig.Core.PdfPoint(50, 700), font);
        return builder.Build();
    }
}
