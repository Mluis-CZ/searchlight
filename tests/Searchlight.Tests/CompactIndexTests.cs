using Microsoft.Data.Sqlite;
using Searchlight.Core.Models;
using Searchlight.Core.Services;
using Xunit;

namespace Searchlight.Tests;

public sealed class SystemFolderRulesTests
{
    [Theory]
    [InlineData(@"C:\Windows", @"C:\", true)]
    [InlineData(@"C:\Program Files (x86)", @"C:\", true)]
    [InlineData(@"C:\Users\alex\AppData", @"C:\", true)]
    [InlineData(@"C:\Users\alex\AppData", @"C:\Users\alex", true)]
    [InlineData(@"C:\Users\alex\.nuget", @"C:\Users\alex", true)]
    [InlineData(@"C:\Users\All Users", @"C:\", true)]
    [InlineData(@"C:\Users\Public", @"C:\", false)]
    [InlineData(@"C:\Users\alex\Documents\app\node_modules", @"C:\Users\alex", true)]
    [InlineData(@"\\server\company\CAD\.git", @"\\server\company", true)]
    // Same names elsewhere are normal folders
    [InlineData(@"C:\Users\alex\Documents\Windows", @"C:\", false)]
    [InlineData(@"C:\Users\alex\Documents\AppData", @"C:\", false)]
    [InlineData(@"\\server\company\Windows", @"\\server\company", false)]
    [InlineData(@"\\server\company\Temp", @"\\server\company", false)]
    [InlineData(@"\\server\company\Cache", @"\\server\company", false)]
    [InlineData(@"D:\Work\Program Files", @"D:\Work", false)]
    // A location that IS such a folder is indexed normally
    [InlineData(@"C:\Users\alex\AppData", @"C:\Users\alex\AppData", false)]
    [InlineData(@"C:\Program Files", @"C:\Program Files", false)]
    public void IsSkippedDirectory(string dir, string root, bool expected)
        => Assert.Equal(expected, SystemFolderRules.IsSkippedDirectory(dir, root));

    [Fact]
    public void IsInsideSkippedFolder_ChecksEveryLevelBelowTheRoot()
    {
        Assert.True(SystemFolderRules.IsInsideSkippedFolder(@"C:\Users\alex\AppData\Local\Temp\x.tmp", @"C:\"));
        Assert.True(SystemFolderRules.IsInsideSkippedFolder(@"D:\src\app\node_modules\lib\index.js", @"D:\src"));
        Assert.False(SystemFolderRules.IsInsideSkippedFolder(@"C:\Users\alex\AppData", @"C:\")); // the folder entry stays
        Assert.False(SystemFolderRules.IsInsideSkippedFolder(@"C:\Users\alex\AppData\Local\x.txt", @"C:\Users\alex\AppData"));
        Assert.False(SystemFolderRules.IsInsideSkippedFolder(@"C:\Users\alex\Documents\plan.pdf", @"C:\"));
    }

    [Fact]
    public async Task Scanner_ListsSkippedFolder_ButNotItsContents()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sl-skip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "app", "node_modules", "lib"));
        File.WriteAllText(Path.Combine(dir, "app", "node_modules", "lib", "index.js"), "x");
        File.WriteAllText(Path.Combine(dir, "app", "main.js"), "x");
        try
        {
            foreach (var parallel in new[] { true, false })
            {
                var scanner = new FileScanner { ParallelEnumeration = parallel };
                var names = new List<string>();
                await foreach (var e in scanner.EnumerateRootAsync(new SearchRoot { Id = 1, Name = "t", Path = dir }))
                {
                    names.Add(e.Name);
                }
                Assert.Contains("node_modules", names);
                Assert.Contains("main.js", names);
                Assert.DoesNotContain("lib", names);
                Assert.DoesNotContain("index.js", names);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}

/// <summary>Indexes made by 0.2.0 and older are upgraded once to the compact layout without losing search results.</summary>
public sealed class CompactIndexUpgradeTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "sl-compact-" + Guid.NewGuid().ToString("N"));

    public CompactIndexUpgradeTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static void Exec(string db, string sql)
    {
        using var c = new SqliteConnection($"Data Source={db}");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static long Scalar(string db, string sql)
    {
        using var c = new SqliteConnection($"Data Source={db}");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    [Fact]
    public async Task OldLayout_IsUpgraded_SkippedFoldersPurged_SearchStillWorks()
    {
        var db = Path.Combine(_tempDir, "index.db");
        var repo = new SQLiteIndexRepository(db);
        await repo.InitializeAsync();
        var root = await new SearchRootService(repo).AddRootAsync("Home", @"C:\Users\alex");

        // Recreate the 0.2.0 layout: four-column FTS with FullPath, its triggers, and the Name index.
        Exec(db, """
            DROP TRIGGER TR_FileIndex_AI; DROP TRIGGER TR_FileIndex_AD; DROP TRIGGER TR_FileIndex_AU;
            DROP TABLE FileIndexFts;
            CREATE VIRTUAL TABLE FileIndexFts USING fts5(Name, ParentPath, FullPath, Extension, content='FileIndex', content_rowid='Id', tokenize='unicode61 remove_diacritics 2');
            CREATE TRIGGER TR_FileIndex_AI AFTER INSERT ON FileIndex BEGIN
                INSERT INTO FileIndexFts(rowid, Name, ParentPath, FullPath, Extension)
                VALUES (new.Id, new.Name, COALESCE(new.ParentPath, ''), new.FullPath, COALESCE(new.Extension, ''));
            END;
            CREATE INDEX IX_FileIndex_Name ON FileIndex(Name);
            """);
        FileIndexEntry E(string path) => new()
        {
            RootId = root.Id,
            Name = Path.GetFileName(path),
            FullPath = path,
            ParentPath = Path.GetDirectoryName(path),
            Extension = Path.GetExtension(path),
            Size = 1,
            LastIndexedUtc = DateTime.UtcNow
        };
        await repo.UpsertBatchAsync([
            E(@"C:\Users\alex\Documents\quarterly budget.xlsx"),
            E(@"C:\Users\alex\AppData\Local\Temp\budget-cache.tmp"),
            E(@"C:\Users\alex\AppData\Local\Temp\x\deep.bin"),
            E(@"C:\Users\alex\AppData")
        ]);
        Exec(db, "INSERT INTO FileContent (FullPath, Status, ExtractedUtc) VALUES ('C:\\Users\\alex\\AppData\\Local\\Temp\\budget-cache.tmp', 1, 'x');");
        SqliteConnection.ClearAllPools();

        var upgraded = new SQLiteIndexRepository(db);
        await upgraded.InitializeAsync();

        Assert.Equal(0, Scalar(db, "SELECT COUNT(*) FROM pragma_table_info('FileIndexFts') WHERE name = 'FullPath';"));
        Assert.Equal(0, Scalar(db, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'IX_FileIndex_Name';"));
        Assert.Equal(2, await upgraded.GetIndexedItemCountAsync()); // the document and the AppData folder entry
        Assert.Equal(0, Scalar(db, "SELECT COUNT(*) FROM FileContent;"));
        Assert.Equal(1, Scalar(db, "SELECT COUNT(*) FROM FileIndexFts WHERE FileIndexFts MATCH 'budget';"));
        Assert.Equal(1, Scalar(db, "SELECT COUNT(*) FROM FileIndexFts WHERE FileIndexFts MATCH 'documents';")); // folder words via ParentPath

        // Triggers match the new layout: inserts, renames and deletes keep FTS in step.
        await upgraded.UpsertBatchAsync([E(@"C:\Users\alex\Documents\invoice 2026.pdf")]);
        Assert.Equal(1, Scalar(db, "SELECT COUNT(*) FROM FileIndexFts WHERE FileIndexFts MATCH 'invoice';"));
        await upgraded.DeleteByFullPathsAsync([@"C:\Users\alex\Documents\invoice 2026.pdf"]);
        Assert.Equal(0, Scalar(db, "SELECT COUNT(*) FROM FileIndexFts WHERE FileIndexFts MATCH 'invoice';"));
        Exec(db, "INSERT INTO FileIndexFts(FileIndexFts) VALUES('integrity-check');");

        // Second start: nothing to do
        SqliteConnection.ClearAllPools();
        await new SQLiteIndexRepository(db).InitializeAsync();
        Assert.Equal(2, Scalar(db, "SELECT COUNT(*) FROM FileIndex;"));
    }
}
