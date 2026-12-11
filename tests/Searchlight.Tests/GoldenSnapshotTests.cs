using System.Diagnostics;
using System.Text.Json;
using Searchlight.Core.Models;
using Searchlight.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit.Abstractions;

namespace Searchlight.Tests;

/// <summary>
/// Phase 2 regression safety net: fixed fixture + fixed queries → golden snapshot
/// of the full top-50 (ids + scores) produced by the CURRENT SQL. Any ranking
/// change in later phases must produce a diff listing query, rank position and
/// item — never a silent change. Regenerate with REGEN_GOLDEN=1.
/// </summary>
public sealed class GoldenSnapshotTests : IDisposable
{
    private static readonly string[] Queries =
        { "huk", "part", "h", "project report", "zzz_no_match_zzz" };

    private static readonly string GoldenPath = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "golden", "search-snapshot.json"));

    private readonly ITestOutputHelper _output;
    private readonly string _tempDir;
    private readonly string _dbPath;

    public GoldenSnapshotTests(ITestOutputHelper output)
    {
        _output = output;
        _tempDir = Path.Combine(Path.GetTempPath(), "Searchlight_Golden_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "index.db");
    }

    private static FileIndexEntry Entry(long rootId, string name, string parent, string ext = "")
        => new()
        {
            RootId = rootId,
            Name = name,
            FullPath = parent + "\\" + name,
            ParentPath = parent,
            IsDirectory = false,
            Extension = string.IsNullOrEmpty(ext) ? Path.GetExtension(name) : ext,
            Size = 1000,
            CreatedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            ModifiedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            LastIndexedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        };

    private async Task<SearchService> SeedAsync()
    {
        var indexRepo = new SQLiteIndexRepository(_dbPath);
        var searchRepo = new SearchRepository(_dbPath);
        var rootService = new SearchRootService(indexRepo);
        var searchService = new SearchService(searchRepo, rootService)
        {
            GlobalExcludedExtensions = ".bak"
        };

        await indexRepo.InitializeAsync();
        var docs = await rootService.AddRootAsync("Docs", @"E:\Docs");
        var disabled = await rootService.AddRootAsync("Disabled", @"E:\Disabled");
        var media = await rootService.AddRootAsync("Media", @"E:\Media", "", "_med_");
        await rootService.SetRootEnabledAsync(disabled.Id, false);

        var entries = new List<FileIndexEntry>
        {
            // Root A: exact, prefix, path-only, excluded, contains, deep-rank
            Entry(docs.Id, "huk.txt", @"E:\Docs"),
            Entry(docs.Id, "hukka_drawing.pdf", @"E:\Docs"),
            Entry(docs.Id, "report.docx", @"E:\Docs\huk_projects"),
            Entry(docs.Id, "huk_backup.bak", @"E:\Docs"),          // globally excluded
            Entry(docs.Id, "notes_huk_mid.txt", @"E:\Docs"),
            Entry(docs.Id, "part_list.csv", @"E:\Docs"),
            Entry(docs.Id, "party.xlsx", @"E:\Docs"),
            Entry(docs.Id, "apartment.docx", @"E:\Docs"),
            Entry(docs.Id, "h_start.txt", @"E:\Docs"),
            Entry(docs.Id, "a_h_end.txt", @"E:\Docs"),
            Entry(docs.Id, "project report.txt", @"E:\Docs"),
            Entry(docs.Id, "project_notes.txt", @"E:\Docs"),
            Entry(docs.Id, "report_final.docx", @"E:\Docs"),

            // Root B: disabled — must never appear
            Entry(disabled.Id, "huk_disabled.txt", @"E:\Disabled"),
            Entry(disabled.Id, "part_disabled.txt", @"E:\Disabled"),

            // Root C: per-root prefix exclusion "_med_" — matches 'huk' via substring
            // fallback but must be filtered by the exclusion clause
            Entry(media.Id, "_med_huk_photo.jpg", @"E:\Media"),
            Entry(media.Id, "huk_clean_photo.jpg", @"E:\Media")
        };

        for (var i = 0; i < 60; i++)
        {
            entries.Add(Entry(docs.Id, $"deep_{i:D3}_huk.txt", @"E:\Docs\deep"));
        }

        await indexRepo.UpsertBatchAsync(entries);
        return searchService;
    }

    private sealed record GoldenItem(long Id, string Name, double Score);

    [Fact]
    public async Task GoldenSnapshot_Top50IdsAndScores()
    {
        var service = await SeedAsync();
        var current = new Dictionary<string, List<GoldenItem>>();

        foreach (var q in Queries)
        {
            var results = await service.SearchAsync(q);
            current[q] = results
                .Take(50)
                .Select(r => new GoldenItem(r.Id, r.Name, r.Score))
                .ToList();
        }

        if (Environment.GetEnvironmentVariable("REGEN_GOLDEN") == "1" || !File.Exists(GoldenPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(GoldenPath)!);
            await File.WriteAllTextAsync(GoldenPath,
                JsonSerializer.Serialize(current, new JsonSerializerOptions { WriteIndented = true }));
            _output.WriteLine($"Golden snapshot written to {GoldenPath}");
            if (Environment.GetEnvironmentVariable("REGEN_GOLDEN") != "1")
            {
                Assert.Fail("Golden snapshot did not exist — generated it. Re-run to compare.");
            }
            return;
        }

        var golden = JsonSerializer.Deserialize<Dictionary<string, List<GoldenItem>>>(
            await File.ReadAllTextAsync(GoldenPath))!;

        var diffs = new List<string>();
        foreach (var q in Queries)
        {
            var expected = golden[q];
            var actual = current[q];
            var max = Math.Max(expected.Count, actual.Count);
            for (var i = 0; i < max; i++)
            {
                var e = i < expected.Count ? expected[i] : null;
                var a = i < actual.Count ? actual[i] : null;
                if (e is null || a is null || e.Id != a.Id || Math.Abs(e.Score - a.Score) > 1e-6)
                {
                    diffs.Add($"query '{q}' rank {i + 1}: expected [{e?.Id} {e?.Name} score={e?.Score:F4}] " +
                              $"but got [{a?.Id} {a?.Name} score={a?.Score:F4}]");
                }
            }
            _output.WriteLine($"{q}: {actual.Count} results, top id={actual.FirstOrDefault()?.Id}");
        }

        Assert.True(diffs.Count == 0,
            $"Golden snapshot mismatch ({diffs.Count} diffs):\n" + string.Join("\n", diffs.Take(20)));
    }

    [Fact]
    public async Task NameDominatedQuery_RanksExactAndPrefixFirst()
    {
        var service = await SeedAsync();
        var results = await service.SearchAsync("huk");
        Assert.Equal(50, results.Count);
        Assert.Equal("huk.txt", results[0].Name);          // exact-name boost wins
        Assert.DoesNotContain(results, r => r.Name == "huk_backup.bak");      // excluded
        Assert.DoesNotContain(results, r => r.Name == "_med_huk_photo.jpg"); // per-root excluded
        Assert.DoesNotContain(results, r => r.Name == "huk_disabled.txt");    // disabled root
    }

    [Fact]
    public async Task SearchPage_PagesThroughResultsWithoutDuplicates()
    {
        var service = await SeedAsync();
        var page1 = await service.SearchPageAsync("deep", null, 0, default);
        var page2 = await service.SearchPageAsync("deep", null, page1.Items.Count, default);

        Assert.True(page1.HasMore);
        Assert.Equal(50, page1.Items.Count);
        Assert.Equal(10, page2.Items.Count);
        Assert.False(page2.HasMore);
        var ids1 = page1.Items.Select(i => i.Id).ToHashSet();
        Assert.Empty(page2.Items.Where(i => ids1.Contains(i.Id))); // no dup across pages
        Assert.All(page1.Items.Concat(page2.Items), i => Assert.Contains("huk", i.Name, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SearchPage_LastPageReportsNoMore()
    {
        var service = await SeedAsync();
        var page = await service.SearchPageAsync("zzz_no_match_zzz", null, 0, default);
        Assert.False(page.HasMore);
        Assert.Empty(page.Items);

        var tiny = await service.SearchPageAsync("part", null, 0, default);
        Assert.False(tiny.HasMore); // "part" has ~3 hits < limit
    }

    [Fact]
    public async Task NameLower_BackfillsExistingRowsInBatches()
    {
        _ = await SeedAsync();
        await using (var conn = new SqliteConnection($"Data Source={_dbPath}"))
        {
            conn.Open();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE FileIndex SET NameLower = NULL WHERE Name = 'huk.txt';";
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        }

        // Re-running InitializeAsync applies the rerunnable migration
        var repo = new SQLiteIndexRepository(_dbPath);
        await repo.InitializeAsync();

        await using var verify = new SqliteConnection($"Data Source={_dbPath}");
        verify.Open();
        await using var check = verify.CreateCommand();
        check.CommandText = "SELECT NameLower FROM FileIndex WHERE Name = 'huk.txt';";
        Assert.Equal("huk.txt", await check.ExecuteScalarAsync());
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); // pooled handles keep the db file
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
