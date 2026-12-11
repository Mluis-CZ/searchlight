using System.Diagnostics;
using Searchlight.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Searchlight.Tests;

/// <summary>
/// Opt-in (SEARCHLIGHT_SYNC_BENCH=1) sync benchmark against a consistent COPY of the production
/// index (SQLite backup API — safe while the app runs). Syncs the largest enabled root
/// and writes stage timings to %TEMP%\searchlight-sync-bench.txt. Never touches the real DB.
/// </summary>
public sealed class SyncBenchmarkTests
{
    [Fact]
    public async Task ProductionCopy_FullSync_StageTimings()
    {
        if (Environment.GetEnvironmentVariable("SEARCHLIGHT_SYNC_BENCH") != "1")
        {
            return;
        }

        var source = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Searchlight", "index.db");
        var copy = Path.Combine(Path.GetTempPath(), $"sl-bench-{Guid.NewGuid():N}.db");
        var report = new List<string>();
        var listener = new TextWriterTraceListener(new StringWriter());
        Trace.Listeners.Add(listener);
        try
        {
            var sw = Stopwatch.StartNew();
            using (var src = new SqliteConnection($"Data Source={source};Mode=ReadOnly"))
            using (var dst = new SqliteConnection($"Data Source={copy}"))
            {
                src.Open();
                dst.Open();
                src.BackupDatabase(dst);
            }
            SqliteConnection.ClearAllPools();
            report.Add($"backup copy: {sw.ElapsedMilliseconds} ms, {new FileInfo(copy).Length / 1048576.0:0.0} MB");

            var repo = new SQLiteIndexRepository(copy);
            await repo.InitializeAsync();
            var roots = await repo.GetRootsAsync();
            var root = roots.Where(r => r.Enabled).OrderByDescending(r => r.IndexedItemCount).First();
            report.Add($"root: '{root.Name}' {root.Path} ({root.IndexedItemCount:N0} items)");

            sw.Restart();
            var map = await repo.GetRootMetadataMapAsync(root.Id);
            report.Add($"metadata map load: {sw.ElapsedMilliseconds} ms ({map.Count:N0} rows)");

            // Split the map load: raw SQLite row reading vs. strings/dictionary, with and without mmap
            foreach (var mmap in new[] { false, true })
            {
                using var conn = new SqliteConnection($"Data Source={copy}");
                conn.Open();
                using (var p = conn.CreateCommand())
                {
                    p.CommandText = mmap ? "PRAGMA mmap_size = 1073741824;" : "PRAGMA mmap_size = 0;";
                    p.ExecuteNonQuery();
                }
                using var q = conn.CreateCommand();
                q.CommandText = "SELECT FullPath, IsDirectory, Size, ModifiedUtc FROM FileIndex WHERE RootId = $r;";
                q.Parameters.AddWithValue("$r", root.Id);
                var raw = Stopwatch.StartNew();
                long rows = 0;
                using (var rd = q.ExecuteReader())
                {
                    while (rd.Read())
                    {
                        rows++;
                    }
                }
                report.Add($"  raw SQL read (no strings) mmap={mmap}: {raw.ElapsedMilliseconds} ms ({rows:N0} rows)");
                using (var plan = conn.CreateCommand())
                {
                    plan.CommandText = "EXPLAIN QUERY PLAN " + q.CommandText;
                    plan.Parameters.AddWithValue("$r", root.Id);
                    using var pr = plan.ExecuteReader();
                    while (pr.Read())
                    {
                        report.Add("  plan: " + pr.GetString(3));
                    }
                }
            }

            async Task<HashSet<string>> Walk(FileScanner scanner, string label)
            {
                var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var walk = Stopwatch.StartNew();
                await foreach (var e in scanner.EnumerateRootAsync(root))
                {
                    paths.Add(e.FullPath);
                }
                report.Add($"{label}: {walk.ElapsedMilliseconds} ms ({paths.Count:N0} entries, {paths.Count * 1000.0 / Math.Max(1, walk.ElapsedMilliseconds):N0}/s)");
                return paths;
            }

            var sequential = await Walk(new FileScanner { ParallelEnumeration = false }, "enumeration sequential (old)");
            var parallel = await Walk(new FileScanner(), "enumeration parallel (new)");
            var onlySeq = sequential.Except(parallel).Take(5).ToList();
            var onlyPar = parallel.Except(sequential).Take(5).ToList();
            report.Add($"same path set: {sequential.SetEquals(parallel)} (only-old={sequential.Count(p => !parallel.Contains(p))}, only-new={parallel.Count(p => !sequential.Contains(p))})");
            report.AddRange(onlySeq.Select(p => "  only-old: " + p));
            report.AddRange(onlyPar.Select(p => "  only-new: " + p));

            var coordinator = new IndexingCoordinator(repo, new SearchRootService(repo), new FileScanner());
            long progressEvents = 0;
            coordinator.IndexingProgressChanged += (_, _) => Interlocked.Increment(ref progressEvents);
            sw.Restart();
            await coordinator.SynchronizeRootAsync(root.Id);
            report.Add($"full sync: {sw.ElapsedMilliseconds} ms, progress events: {progressEvents:N0}");

            if (Environment.GetEnvironmentVariable("SEARCHLIGHT_REBUILD_BENCH") is { Length: > 0 } variants)
            {
                // "batch:cacheKb" per rebuild run — exercises the production bulk-load path
                foreach (var variant in variants.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    var parts = variant.Split(':');
                    var batch = int.Parse(parts[0]);
                    var cacheKb = int.Parse(parts[1]);
                    SqliteConnection.ClearAllPools();
                    var vRepo = new SQLiteIndexRepository(copy) { WriteCacheSizeKb = cacheKb };
                    using var vCoord = new IndexingCoordinator(vRepo, new SearchRootService(vRepo), new FileScanner(), batchSize: batch);
                    sw.Restart();
                    await vCoord.RebuildRootIndexAsync(root.Id);
                    report.Add($"rebuild batch={batch} cache={cacheKb / 1024}MB: {sw.ElapsedMilliseconds} ms ({await vRepo.GetIndexedItemCountAsync(root.Id):N0} items)");
                }

                // Correctness: FTS must match FileIndex contents after the bulk path
                using (var ctl = new SqliteConnection($"Data Source={copy}"))
                {
                    ctl.Open();
                    using var chk = ctl.CreateCommand();
                    chk.CommandText = "INSERT INTO FileIndexFts(FileIndexFts) VALUES('integrity-check');";
                    chk.ExecuteNonQuery(); // throws on mismatch
                    using var cnt = ctl.CreateCommand();
                    cnt.CommandText = "SELECT COUNT(1) FROM FileIndexFts WHERE FileIndexFts MATCH 'file OR index OR test';";
                    report.Add($"post-rebuild: integrity-check OK, sample MATCH rows={cnt.ExecuteScalar()}");
                }
            }

            listener.Flush();
            report.AddRange(listener.Writer!.ToString()!.Split('\n').Where(l => l.Contains("[SyncPerf]")).Select(l => l.Trim()));
            coordinator.Dispose();
        }
        finally
        {
            Trace.Listeners.Remove(listener);
            SqliteConnection.ClearAllPools();
            foreach (var f in new[] { copy, copy + "-wal", copy + "-shm" })
            {
                try { File.Delete(f); } catch { }
            }
            File.WriteAllLines(Path.Combine(Path.GetTempPath(), "sl-sync-bench.txt"), report);
        }
    }
}
