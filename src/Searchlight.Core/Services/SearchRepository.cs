using System.Globalization;
using System.Text;
using Searchlight.Core.Models;
using Microsoft.Data.Sqlite;

namespace Searchlight.Core.Services;

public sealed class SearchRepository : ISearchRepository
{
    private readonly string _connectionString;

    public string DatabasePath { get; }

    public SearchRepository(string? databasePath = null)
    {
        DatabasePath = databasePath ?? LocalDatabaseConfig.GetDefaultDatabasePath();
        LocalDatabaseConfig.ValidateLocalDatabasePath(DatabasePath);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            DefaultTimeout = 10
        }.ToString();
    }

    public Task<IReadOnlyList<SearchResult>> SearchAsync(
        string query,
        IReadOnlyList<long> rootIds,
        int limit = 50,
        CancellationToken cancellationToken = default)
        => SearchAsync(query, rootIds, limit, SearchFileTypeFilter.All, cancellationToken);

    public Task<IReadOnlyList<SearchResult>> SearchAsync(
        string query,
        IReadOnlyList<long> rootIds,
        int limit,
        SearchFileTypeFilter fileTypeFilter,
        CancellationToken cancellationToken = default)
        => SearchAsync(query, rootIds, limit, fileTypeFilter, null, null, null, cancellationToken);

    /// <summary>
    /// Phase 1 warm-up: sequentially reads index.db (+ WAL) on a background call to
    /// fill the OS file cache, then runs a trivial query to warm the SQLite page
    /// cache — so the first user search doesn't pay the cold-disk penalty.
    /// Never throws: missing/locked/rebuilding DB just logs and returns.
    /// </summary>
    public static async Task WarmUpIndexAsync(string? databasePath = null)
    {
        try
        {
            var path = databasePath ?? LocalDatabaseConfig.GetDefaultDatabasePath();
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            foreach (var file in new[] { path, path + "-wal" })
            {
                if (!File.Exists(file))
                {
                    continue;
                }
                try
                {
                    await using var fs = new FileStream(
                        file, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.SequentialScan);
                    var buf = new byte[1 << 20];
                    while (await fs.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false) > 0) { }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.WriteLine($"[WarmUp] read {file} failed: {ex.Message}");
                }
            }

            await using var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = path,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = true,
                    DefaultTimeout = 10
                }.ToString());
            await connection.OpenAsync().ConfigureAwait(false);
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT rowid FROM FileIndexFts LIMIT 5;";
            await cmd.ExecuteScalarAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[WarmUp] skipped: {ex.Message}");
        }
    }

    public async Task<IReadOnlyList<SearchResult>> SearchAsync(
        string query,
        IReadOnlyList<long> rootIds,
        int limit,
        SearchFileTypeFilter fileTypeFilter,
        IReadOnlyList<string>? globalExcludedExtensions,
        IReadOnlyList<string>? globalExcludedPrefixes,
        IReadOnlyDictionary<long, SearchExclusionRule>? perRootExclusions,
        CancellationToken cancellationToken = default)
        => (await SearchPageAsync(query, rootIds, limit, 0, fileTypeFilter,
            globalExcludedExtensions, globalExcludedPrefixes, perRootExclusions, cancellationToken)
            .ConfigureAwait(false)).Items;

    public Task<SearchPage> SearchPageAsync(
        string query,
        IReadOnlyList<long> rootIds,
        int limit,
        int offset,
        SearchFileTypeFilter fileTypeFilter,
        IReadOnlyList<string>? globalExcludedExtensions,
        IReadOnlyList<string>? globalExcludedPrefixes,
        IReadOnlyDictionary<long, SearchExclusionRule>? perRootExclusions,
        CancellationToken cancellationToken = default)
        => SearchPageAsync(query, rootIds, limit, offset, fileTypeFilter, globalExcludedExtensions,
            globalExcludedPrefixes, perRootExclusions, SearchRefinement.Default, cancellationToken);

    public async Task<SearchPage> SearchPageAsync(
        string query,
        IReadOnlyList<long> rootIds,
        int limit,
        int offset,
        SearchFileTypeFilter fileTypeFilter,
        IReadOnlyList<string>? globalExcludedExtensions,
        IReadOnlyList<string>? globalExcludedPrefixes,
        IReadOnlyDictionary<long, SearchExclusionRule>? perRootExclusions,
        SearchRefinement refinement,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        refinement ??= SearchRefinement.Default;

        if (rootIds is null || rootIds.Count == 0 || limit <= 0 || offset < 0)
        {
            return new SearchPage([], false);
        }

        if (!File.Exists(DatabasePath))
        {
            return new SearchPage([], false);
        }

        var perfSw = System.Diagnostics.Stopwatch.StartNew();
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var openMs = perfSw.Elapsed.TotalMilliseconds;
        perfSw.Restart();

        await using (var pragmaCmd = connection.CreateCommand())
        {
            pragmaCmd.CommandText = """
                PRAGMA busy_timeout = 5000;
                PRAGMA temp_store = MEMORY;
                PRAGMA mmap_size = 1073741824;
                PRAGMA cache_size = -64000;
                """;
            await pragmaCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var cmd = connection.CreateCommand();
        var rootParams = BuildRootFilterParameters(cmd, rootIds);
        var typeFilterSql = BuildFileTypeFilterSql(fileTypeFilter);
        var exclusionSql = BuildExclusionSql(cmd, globalExcludedExtensions, globalExcludedPrefixes, perRootExclusions)
            + BuildModifiedSinceSql(cmd, refinement) + BuildExtensionsSql(cmd, refinement) + BuildSizeSql(cmd, refinement);

        var trimmed = query?.Trim() ?? string.Empty;
        var ftsMatchQuery = BuildFts5MatchExpression(trimmed);

        if (string.IsNullOrEmpty(ftsMatchQuery))
        {
            return new SearchPage([], false);
        }

        // One letter or digit: "a" is a token prefix of most of a large index (~800k rows),
        // so ranking it costs seconds. When many names START with it, those are what the user
        // means: read them straight off the NameLower index in order (under 1 ms a page).
        // Few name starts (small index, rare letter) keep the full search, which is cheap then
        // and also finds the letter as a word inside names. The choice depends only on the
        // index, so every page of one query takes the same path.
        if (trimmed.Length == 1 && char.IsLetterOrDigit(trimmed[0])
            && await CountNameStartsAsync(connection, trimmed.ToLowerInvariant(), rootIds, SingleCharacterFastPathMinNames, cancellationToken).ConfigureAwait(false)
               >= SingleCharacterFastPathMinNames)
        {
            var single = await SingleCharacterPageAsync(cmd, trimmed.ToLowerInvariant(), rootParams, typeFilterSql, exclusionSql,
                refinement, limit, offset, cancellationToken).ConfigureAwait(false);
            System.Diagnostics.Trace.WriteLine(
                $"[SearchPerf] '{trimmed}' -> single-character fast path {perfSw.Elapsed.TotalMilliseconds:0.0}ms rows={single.Items.Count}");
            return single;
        }

        // Phase 4 two-stage: the FTS5 'rank' fast path streams the top-N candidates
        // (~600) by weighted bm25 — no JOIN/CASE/bm25() UDF per matched row. Exact and
        // prefix name hits are unioned in from the NameLower index so a strong name
        // match can never be crowded out of the candidate window. Filters and the
        // final Score apply only to that small set.
        cmd.CommandText = $"""
            WITH cand AS (
                SELECT rowid, rank AS Bm
                FROM FileIndexFts
                WHERE FileIndexFts MATCH $matchQuery
                ORDER BY rank
                LIMIT $candidateLimit
            ),
            candidates AS (
                SELECT rowid, MIN(Bm) AS Bm
                FROM (
                    SELECT rowid, Bm FROM cand
                    UNION ALL
                    SELECT f2.Id, 0.0
                    FROM FileIndex f2
                    WHERE (f2.NameLower = $ql OR (f2.NameLower >= $ql AND f2.NameLower < $qlUpper))
                      AND +f2.RootId IN ({rootParams}) -- '+': stay on the NameLower range, never scan a whole root
                )
                GROUP BY rowid
            )
            SELECT
                f.Id,
                f.Name,
                f.FullPath,
                COALESCE(f.ParentPath, ''),
                f.RootId,
                r.Name AS RootName,
                f.IsDirectory,
                COALESCE(f.Extension, ''),
                f.Size,
                f.ModifiedUtc,
                (-c.Bm
                 + CASE
                     WHEN f.NameLower = $ql THEN 1000.0
                     WHEN f.NameLower >= $ql AND f.NameLower < $qlUpper THEN 250.0
                     WHEN f.NameLower LIKE $containsPattern THEN 100.0
                     ELSE 0.0
                   END) AS Score
            FROM candidates c
            INNER JOIN FileIndex f ON f.Id = c.rowid
            INNER JOIN SearchRoot r ON r.Id = f.RootId
            WHERE f.RootId IN ({rootParams}){typeFilterSql}{exclusionSql}
            ORDER BY {refinement.OrderBySql}
            LIMIT $fetchLimit OFFSET $offset;
            """;
        var pMatch = cmd.Parameters.Add("$matchQuery", SqliteType.Text);
        // A sort or date filter acts on the candidate window — widen it so it reorders/filters
        // the real match set, not just the top few hundred by relevance (still ms on FTS5 rank).
        var candidateLimit = Math.Max((offset + limit + 1) * 6, 400);
        cmd.Parameters.AddWithValue("$candidateLimit", refinement.IsDefault ? candidateLimit : Math.Max(candidateLimit, RefinedCandidateLimit));
        var queryLower = trimmed.ToLowerInvariant();
        cmd.Parameters.AddWithValue("$ql", queryLower);
        cmd.Parameters.AddWithValue("$qlUpper", queryLower + "\U0010FFFF");
        cmd.Parameters.AddWithValue("$containsPattern", "%" + EscapeLikePrefix(queryLower) + "%");
        cmd.Parameters.AddWithValue("$fetchLimit", limit + 1);
        cmd.Parameters.AddWithValue("$offset", offset);

        var results = new List<SearchResult>(Math.Min(limit, 64));
        var seenIds = new HashSet<long>();

        // Single query path for all pages: mixing name-first (page 1) with the broad
        // query (page 2+) produced different orderings and cross-page duplicates.
        // The two-stage 'rank' window already handles the large-match case, so
        // name-first was redundant — removed for consistent pagination.
        pMatch.Value = ftsMatchQuery;
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            var execMs = perfSw.Elapsed.TotalMilliseconds;
            perfSw.Restart();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var item = ReadResultRow(reader);
                if (seenIds.Add(item.Id))
                {
                    results.Add(item);
                }
            }
            System.Diagnostics.Trace.WriteLine(
                $"[SearchPerf] '{trimmed}' -> open={openMs:0.0}ms exec={execMs:0.0}ms read={perfSw.Elapsed.TotalMilliseconds:0.0}ms rows={results.Count}");
        }

        // If FTS5 token-prefix match returned fewer than limit results (e.g. part number embedded
        // mid-token such as "PN016.3022" or searching the trailing digits "232-367" of "00232-367"),
        // supplement with a local SQLite substring query on FileIndex.Name / FullPath filtered by RootId.
        // Fallback only when FTS couldn't fill limit+1 rows (the probe row must survive
        // untouched until the final has-more decision below).
        if (results.Count == 0 || (results.Count < limit + 1 && trimmed.Length >= 3))
        {
            await AppendSubstringFallbackResultsAsync(
                connection,
                trimmed,
                rootIds,
                fileTypeFilter,
                globalExcludedExtensions,
                globalExcludedPrefixes,
                perRootExclusions,
                limit + 1 - results.Count,
                offset,
                results,
                seenIds,
                refinement,
                WideScopeRows,
                cancellationToken).ConfigureAwait(false);
        }

        var hasMore = results.Count > limit;
        if (hasMore)
        {
            results.RemoveAt(results.Count - 1);
        }

        return new SearchPage(results, hasMore);
    }

    /// <summary>
    /// Browse views. Recently changed walks IX_FileIndex_ModifiedUtc backwards (a page in ~1 ms).
    /// Duplicates groups files by (Size, NameLower) on the covering partial index
    /// IX_FileIndex_Duplicates: no file is opened or hashed, so "duplicate" means same name and
    /// same size. Groups come biggest wasted space first, copies of one file together.
    /// </summary>
    public async Task<SearchPage> BrowsePageAsync(
        SearchView view,
        string nameFilter,
        IReadOnlyList<long> rootIds,
        int limit,
        int offset,
        SearchFileTypeFilter fileTypeFilter,
        IReadOnlyList<string>? globalExcludedExtensions,
        IReadOnlyList<string>? globalExcludedPrefixes,
        IReadOnlyDictionary<long, SearchExclusionRule>? perRootExclusions,
        SearchRefinement refinement,
        CancellationToken cancellationToken = default)
    {
        refinement ??= SearchRefinement.Default;
        if (view == SearchView.Normal || rootIds is null || rootIds.Count == 0 || limit <= 0 || offset < 0 || !File.Exists(DatabasePath))
        {
            return new SearchPage([], false);
        }

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (var pragmaCmd = connection.CreateCommand())
        {
            pragmaCmd.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA temp_store = MEMORY; PRAGMA mmap_size = 1073741824; PRAGMA cache_size = -64000;";
            await pragmaCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var cmd = connection.CreateCommand();
        var rootParams = BuildRootFilterParameters(cmd, rootIds);
        // Same filters as a search; every filter here reads f.* only, so it can sit in both halves below
        var filterSql = BuildFileTypeFilterSql(fileTypeFilter)
            + BuildExclusionSql(cmd, globalExcludedExtensions, globalExcludedPrefixes, perRootExclusions)
            + BuildModifiedSinceSql(cmd, refinement) + BuildExtensionsSql(cmd, refinement) + BuildSizeSql(cmd, refinement);
        var words = (nameFilter ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < words.Length; i++)
        {
            filterSql += $" AND f.Name LIKE $name{i} ESCAPE '\\'";
            cmd.Parameters.AddWithValue($"$name{i}", "%" + EscapeLikeSqlWildcards(words[i]) + "%");
        }

        const string Columns = """
                f.Id,
                f.Name,
                f.FullPath,
                COALESCE(f.ParentPath, ''),
                f.RootId,
                r.Name AS RootName,
                f.IsDirectory,
                COALESCE(f.Extension, ''),
                f.Size,
                f.ModifiedUtc
            """;
        // '+f.RootId': keep SQLite on the ModifiedUtc / duplicates index instead of walking a root
        cmd.CommandText = view == SearchView.RecentlyChanged
            ? $"""
                SELECT {Columns}, 0.0 AS Score, 0 AS Copies
                FROM FileIndex f
                INNER JOIN SearchRoot r ON r.Id = +f.RootId
                WHERE f.IsDirectory = 0 AND f.ModifiedUtc <= $notAfter
                  AND +f.RootId IN ({rootParams}){filterSql}
                ORDER BY f.ModifiedUtc DESC, f.Id
                LIMIT $fetchLimit OFFSET $offset;
                """
            : $"""
                WITH g AS MATERIALIZED (
                    SELECT f.Size, f.NameLower, COUNT(*) AS Copies
                    FROM FileIndex f
                    WHERE f.IsDirectory = 0 AND f.Size > 0 AND +f.RootId IN ({rootParams}){filterSql}
                    GROUP BY f.Size, f.NameLower
                    HAVING COUNT(*) > 1),
                ordered AS MATERIALIZED (
                    SELECT Size, NameLower, Copies FROM g ORDER BY Size * (Copies - 1) DESC, NameLower)
                SELECT {Columns}, 0.0 AS Score, o.Copies
                FROM ordered o
                INNER JOIN FileIndex f ON f.Size = o.Size AND f.NameLower = o.NameLower
                    AND f.IsDirectory = 0 AND f.Size > 0 AND +f.RootId IN ({rootParams}){filterSql}
                INNER JOIN SearchRoot r ON r.Id = +f.RootId
                LIMIT $fetchLimit OFFSET $offset;
                """;
        // A wrong clock on a share can stamp files years ahead: they would sit on top for ever
        cmd.Parameters.AddWithValue("$notAfter", DateTime.UtcNow.AddDays(1).ToString("O"));
        cmd.Parameters.AddWithValue("$fetchLimit", limit + 1);
        cmd.Parameters.AddWithValue("$offset", offset);

        var results = new List<SearchResult>(limit + 1);
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var row = ReadResultRow(reader);
                var copies = reader.GetInt32(11);
                results.Add(copies > 1 ? row.WithDuplicateCount(copies) : row);
            }
        }
        var hasMore = results.Count > limit;
        if (hasMore)
        {
            results.RemoveAt(results.Count - 1);
        }
        return new SearchPage(results, hasMore);
    }

    /// <summary>Names starting with one character, from this many on, use the index-order fast path.</summary>
    public const int SingleCharacterFastPathMinNames = 300;

    private static async Task<int> CountNameStartsAsync(
        SqliteConnection connection, string queryLower, IReadOnlyList<long> rootIds, int cap, CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        var rootParams = BuildRootFilterParameters(cmd, rootIds);
        cmd.CommandText = $"""
            SELECT COUNT(*) FROM (
                SELECT 1 FROM FileIndex
                WHERE NameLower >= $ql AND NameLower < $qlUpper AND +RootId IN ({rootParams})
                LIMIT $cap);
            """;
        cmd.Parameters.AddWithValue("$ql", queryLower);
        cmd.Parameters.AddWithValue("$qlUpper", queryLower + "􏿿");
        cmd.Parameters.AddWithValue("$cap", cap);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }

    private static async Task<SearchPage> SingleCharacterPageAsync(
        SqliteCommand cmd,
        string queryLower,
        string rootParams,
        string typeFilterSql,
        string exclusionSql,
        SearchRefinement refinement,
        int limit,
        int offset,
        CancellationToken cancellationToken)
    {
        // Relevance = the exact one-letter name first, then alphabetical: exactly NameLower index
        // order, so SQLite stops after one page. Other sorts (date/size) sort the prefix range.
        // 'r.Id = +f.RootId': without the '+' SQLite may walk a whole root via IX_FileIndex_RootId.
        var orderBy = refinement.Sort == SearchSortOrder.Relevance ? "f.NameLower, f.Id" : refinement.OrderBySql;
        cmd.CommandText = $"""
            SELECT
                f.Id,
                f.Name,
                f.FullPath,
                COALESCE(f.ParentPath, ''),
                f.RootId,
                r.Name AS RootName,
                f.IsDirectory,
                COALESCE(f.Extension, ''),
                f.Size,
                f.ModifiedUtc,
                CASE WHEN f.NameLower = $ql THEN 1000.0 ELSE 250.0 END AS Score
            FROM FileIndex f
            INNER JOIN SearchRoot r ON r.Id = +f.RootId
            WHERE f.NameLower >= $ql AND f.NameLower < $qlUpper
              AND +f.RootId IN ({rootParams}){typeFilterSql}{exclusionSql}
            ORDER BY {orderBy}
            LIMIT $fetchLimit OFFSET $offset;
            """;
        cmd.Parameters.AddWithValue("$ql", queryLower);
        cmd.Parameters.AddWithValue("$qlUpper", queryLower + "􏿿");
        cmd.Parameters.AddWithValue("$fetchLimit", limit + 1);
        cmd.Parameters.AddWithValue("$offset", offset);

        var results = new List<SearchResult>(limit + 1);
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                results.Add(ReadResultRow(reader));
            }
        }
        var hasMore = results.Count > limit;
        if (hasMore)
        {
            results.RemoveAt(results.Count - 1);
        }
        return new SearchPage(results, hasMore);
    }

    /// <summary>
    /// Files whose extracted TEXT matches the query (FileContentFts, filled in the background).
    /// Joined to FileIndex, so scope, type filter, exclusions and date/extension refinements apply
    /// exactly as for name hits, and text of a file that left the index never surfaces.
    /// Each hit carries a short snippet around the match.
    /// </summary>
    public async Task<SearchPage> SearchContentPageAsync(
        string query,
        IReadOnlyList<long> rootIds,
        int limit,
        int offset,
        SearchFileTypeFilter fileTypeFilter,
        IReadOnlyList<string>? globalExcludedExtensions,
        IReadOnlyList<string>? globalExcludedPrefixes,
        IReadOnlyDictionary<long, SearchExclusionRule>? perRootExclusions,
        SearchRefinement refinement,
        CancellationToken cancellationToken = default)
    {
        refinement ??= SearchRefinement.Default;
        var match = BuildFts5MatchExpression(query?.Trim());
        if (rootIds is null || rootIds.Count == 0 || limit <= 0 || offset < 0 || match.Length == 0 || !File.Exists(DatabasePath))
        {
            return new SearchPage([], false);
        }

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();

        // Databases from before content search have no FileContentFts yet: no text hits, not an error
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'FileContentFts';";
        if (await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
        {
            return new SearchPage([], false);
        }

        var rootParams = BuildRootFilterParameters(cmd, rootIds);
        var typeFilterSql = BuildFileTypeFilterSql(fileTypeFilter);
        var exclusionSql = BuildExclusionSql(cmd, globalExcludedExtensions, globalExcludedPrefixes, perRootExclusions)
            + BuildModifiedSinceSql(cmd, refinement) + BuildExtensionsSql(cmd, refinement) + BuildSizeSql(cmd, refinement);
        var orderBy = refinement.IsDefault ? "t.rank" : refinement.OrderBySql;

        cmd.CommandText = $"""
            SELECT
                f.Id,
                f.Name,
                f.FullPath,
                COALESCE(f.ParentPath, ''),
                f.RootId,
                r.Name AS RootName,
                f.IsDirectory,
                COALESCE(f.Extension, ''),
                f.Size,
                f.ModifiedUtc,
                -t.rank AS Score,
                snippet(FileContentFts, 0, '', '', '…', 14) AS Snippet
            FROM FileContentFts t
            INNER JOIN FileContent c ON c.Id = t.rowid
            INNER JOIN FileIndex f ON f.FullPath = c.FullPath
            INNER JOIN SearchRoot r ON r.Id = f.RootId
            WHERE FileContentFts MATCH $match
              AND f.RootId IN ({rootParams}){typeFilterSql}{exclusionSql}
            ORDER BY {orderBy}
            LIMIT $fetchLimit OFFSET $offset;
            """;
        cmd.Parameters.AddWithValue("$match", match);
        cmd.Parameters.AddWithValue("$fetchLimit", limit + 1);
        cmd.Parameters.AddWithValue("$offset", offset);

        var results = new List<SearchResult>();
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var row = ReadResultRow(reader);
                results.Add(row.WithContentSnippet(reader.IsDBNull(11) ? string.Empty : reader.GetString(11)));
            }
        }

        var hasMore = results.Count > limit;
        if (hasMore)
        {
            results.RemoveAt(results.Count - 1);
        }
        return new SearchPage(results, hasMore);
    }

    /// <summary>Candidate window used when a sort or date filter is active.</summary>
    public const int RefinedCandidateLimit = 5000;

    /// <summary>ModifiedUtc is stored as round-trip "O" UTC text, so string comparison is chronological.</summary>
    private static string BuildModifiedSinceSql(SqliteCommand cmd, SearchRefinement refinement)
    {
        if (refinement.ModifiedSinceUtc(DateTime.Now) is not { } since)
        {
            return string.Empty;
        }
        cmd.Parameters.AddWithValue("$modifiedSince", since.ToString("O", CultureInfo.InvariantCulture));
        return " AND f.ModifiedUtc >= $modifiedSince";
    }

    /// <summary><c>size:</c> filter from the query: files within the byte range.</summary>
    private static string BuildSizeSql(SqliteCommand cmd, SearchRefinement refinement)
    {
        if (!refinement.HasSizeRange)
        {
            return string.Empty;
        }
        var sql = " AND f.IsDirectory = 0 AND f.Size IS NOT NULL";
        if (refinement.MinSize is { } min)
        {
            cmd.Parameters.AddWithValue("$minSize", min);
            sql += " AND f.Size >= $minSize";
        }
        if (refinement.MaxSize is { } max)
        {
            cmd.Parameters.AddWithValue("$maxSize", max);
            sql += " AND f.Size <= $maxSize";
        }
        return sql;
    }

    /// <summary><c>ext:</c> filter from the query: only these extensions (files only).</summary>
    private static string BuildExtensionsSql(SqliteCommand cmd, SearchRefinement refinement)
    {
        if (!refinement.HasExtensions)
        {
            return string.Empty;
        }
        var names = new List<string>();
        for (var i = 0; i < refinement.Extensions!.Count; i++)
        {
            names.Add($"$onlyExt{i}");
            cmd.Parameters.AddWithValue($"$onlyExt{i}", refinement.Extensions[i].ToLowerInvariant());
        }
        return $" AND f.IsDirectory = 0 AND LOWER(f.Extension) IN ({string.Join(", ", names)})";
    }

    private static string BuildFileTypeFilterSql(SearchFileTypeFilter filter)
    {
        if (filter == SearchFileTypeFilter.All)
        {
            return string.Empty;
        }

        var clauses = new List<string>(6);

        if (filter.HasFlag(SearchFileTypeFilter.FoldersOnly))
        {
            clauses.Add("f.IsDirectory = 1");
        }

        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (filter.HasFlag(SearchFileTypeFilter.Pdf))
        {
            extensions.Add(".pdf");
        }

        if (filter.HasFlag(SearchFileTypeFilter.CadDrawings))
        {
            foreach (var ext in new[] { ".dwg", ".dxf", ".dwf", ".dgn" })
            {
                extensions.Add(ext);
            }
        }

        if (filter.HasFlag(SearchFileTypeFilter.ThreeDModels))
        {
            foreach (var ext in new[] { ".step", ".stp", ".iges", ".igs", ".sldprt", ".sldasm", ".ipt", ".iam", ".stl", ".obj", ".3mf", ".jt", ".x_t", ".x_b" })
            {
                extensions.Add(ext);
            }
        }

        if (filter.HasFlag(SearchFileTypeFilter.Photos))
        {
            foreach (var ext in new[] { ".jpg", ".jpeg", ".png", ".heic", ".heif", ".webp", ".bmp", ".tif", ".tiff", ".gif", ".raw", ".cr2", ".nef", ".svg" })
            {
                extensions.Add(ext);
            }
        }

        if (filter.HasFlag(SearchFileTypeFilter.Office))
        {
            foreach (var ext in new[] { ".xlsx", ".xls", ".xlsm", ".csv", ".docx", ".doc", ".pptx", ".ppt" })
            {
                extensions.Add(ext);
            }
        }

        if (extensions.Count > 0)
        {
            var extList = string.Join(", ", extensions.Select(e => $"'{e.ToLowerInvariant()}'"));
            clauses.Add($"(f.IsDirectory = 0 AND LOWER(f.Extension) IN ({extList}))");
        }

        return clauses.Count == 0
            ? string.Empty
            : $" AND ({string.Join(" OR ", clauses)})";
    }

    private static async Task AppendSubstringFallbackResultsAsync(
        SqliteConnection connection,
        string trimmedQuery,
        IReadOnlyList<long> rootIds,
        SearchFileTypeFilter fileTypeFilter,
        IReadOnlyList<string>? globalExcludedExtensions,
        IReadOnlyList<string>? globalExcludedPrefixes,
        IReadOnlyDictionary<long, SearchExclusionRule>? perRootExclusions,
        int limit,
        int offset,
        List<SearchResult> results,
        HashSet<long> seenIds,
        SearchRefinement refinement,
        int wideScopeRows,
        CancellationToken cancellationToken)
    {
        var terms = trimmedQuery
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (terms.Length == 0)
        {
            return;
        }

        // Two plans: a small scope walks its own rows (~0.3 ms per 1000); a wide one reads only the
        // NameLower covering index of the whole index (~120 ms on 970k rows, vs 450 ms walking it).
        var wideScope = await CountScopeRowsAsync(connection, rootIds, wideScopeRows, cancellationToken).ConfigureAwait(false)
            >= wideScopeRows;
        await using var fallbackCmd = connection.CreateCommand();
        var rootParams = BuildRootFilterParameters(fallbackCmd, rootIds);
        var typeFilterSql = BuildFileTypeFilterSql(fileTypeFilter);
        // The fallback LIKE query must apply the same exclusions as the FTS query,
        // otherwise excluded extensions/prefixes slip back into the result list
        var exclusionSql = BuildExclusionSql(fallbackCmd, globalExcludedExtensions, globalExcludedPrefixes, perRootExclusions)
            + BuildModifiedSinceSql(fallbackCmd, refinement) + BuildExtensionsSql(fallbackCmd, refinement) + BuildSizeSql(fallbackCmd, refinement);
        var whereBuilder = new StringBuilder();
        for (int i = 0; i < terms.Length; i++)
        {
            if (i > 0)
            {
                whereBuilder.Append(" AND ");
            }

            var paramName = $"$like{i}";
            // NameLower = lower(Name) (ASCII) and LIKE ignores ASCII case: both columns match the same rows.
            whereBuilder.Append(wideScope ? "NameLower" : "f.Name").Append($" LIKE {paramName} ESCAPE '\\'");
            fallbackCmd.Parameters.AddWithValue(paramName, "%" + EscapeLikeSqlWildcards(terms[i]) + "%");
        }

        var hits = wideScope ? $"WITH hits AS MATERIALIZED (SELECT Id FROM FileIndex WHERE {whereBuilder})" : string.Empty;
        var source = wideScope ? "hits h CROSS JOIN FileIndex f ON f.Id = h.Id" : "FileIndex f";
        var walkFilter = wideScope ? string.Empty : $" AND {whereBuilder}";
        fallbackCmd.CommandText = $"""
            {hits}
            SELECT
                f.Id,
                f.Name,
                f.FullPath,
                COALESCE(f.ParentPath, ''),
                f.RootId,
                r.Name AS RootName,
                f.IsDirectory,
                COALESCE(f.Extension, ''),
                f.Size,
                f.ModifiedUtc,
                CASE
                    WHEN LOWER(f.Name) LIKE LOWER($prefix) ESCAPE '\' THEN 200.0
                    WHEN LOWER(f.Name) LIKE LOWER($contains) ESCAPE '\' THEN 100.0
                    ELSE 25.0
                END AS Score
            FROM {source}
            INNER JOIN SearchRoot r ON r.Id = f.RootId
            WHERE f.RootId IN ({rootParams}){typeFilterSql}{exclusionSql}{walkFilter}
            ORDER BY {refinement.OrderBySql}
            LIMIT $limit OFFSET $offset;
            """;
        fallbackCmd.Parameters.AddWithValue("$prefix", EscapeLikeSqlWildcards(trimmedQuery) + "%");
        fallbackCmd.Parameters.AddWithValue("$contains", "%" + EscapeLikeSqlWildcards(trimmedQuery) + "%");
        fallbackCmd.Parameters.AddWithValue("$limit", limit);
        fallbackCmd.Parameters.AddWithValue("$offset", offset);

        await using var reader = await fallbackCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = reader.GetInt64(0);
            if (!seenIds.Add(id))
            {
                continue;
            }

            results.Add(new SearchResult
            {
                Id = id,
                Name = reader.GetString(1),
                FullPath = reader.GetString(2),
                ParentPath = reader.GetString(3),
                RootId = reader.GetInt64(4),
                RootName = reader.GetString(5),
                IsDirectory = reader.GetInt64(6) != 0,
                Extension = reader.GetString(7),
                Size = reader.IsDBNull(8) ? null : reader.GetInt64(8),
                ModifiedUtc = reader.IsDBNull(9) ? null : SQLiteIndexRepository.ParseUtcDate(reader.GetString(9)),
                Score = reader.IsDBNull(10) ? 0.0 : reader.GetDouble(10)
            });
        }
    }

    private static string EscapeLikeSqlWildcards(string input)
    {
        return input
            .Replace(@"\", @"\\", StringComparison.Ordinal)
            .Replace("%", @"\%", StringComparison.Ordinal)
            .Replace("_", @"\_", StringComparison.Ordinal);
    }

    /// <summary>
    /// Builds the SQL exclusion clause so excluded extensions/prefixes are filtered
    /// inside the query — LIMIT then applies to valid results only (no silent drops).
    /// Files only: directories are never excluded, matching ShouldExcludeFile semantics.
    /// </summary>
    private static string BuildExclusionSql(
        SqliteCommand cmd,
        IReadOnlyList<string>? globalExts,
        IReadOnlyList<string>? globalPrefixes,
        IReadOnlyDictionary<long, SearchExclusionRule>? perRoot)
    {
        var hasGlobal = (globalExts?.Count ?? 0) > 0 || (globalPrefixes?.Count ?? 0) > 0;
        var hasPerRoot = perRoot is { Count: > 0 };
        if (!hasGlobal && !hasPerRoot)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(" AND (f.IsDirectory = 1 OR (1=1");

        if (globalExts is { Count: > 0 })
        {
            var pars = new string[globalExts.Count];
            for (var i = 0; i < globalExts.Count; i++)
            {
                pars[i] = $"$gext{i}";
                cmd.Parameters.AddWithValue(pars[i], globalExts[i].ToLowerInvariant());
            }
            sb.Append($" AND LOWER(f.Extension) NOT IN ({string.Join(",", pars)})");
        }

        if (globalPrefixes is { Count: > 0 })
        {
            for (var i = 0; i < globalPrefixes.Count; i++)
            {
                var p = $"$gpre{i}";
                // SQLite LIKE has no [] classes — use ESCAPE '\' with \-escaping
                cmd.Parameters.AddWithValue(p, EscapeLikeForSqlite(globalPrefixes[i]) + "%");
                sb.Append($" AND f.Name NOT LIKE {p} ESCAPE '\\'");
            }
        }

        if (hasPerRoot)
        {
            var k = 0;
            foreach (var (rootId, rule) in perRoot!)
            {
                var inner = new StringBuilder("1=1");
                if (rule.Extensions.Count > 0)
                {
                    var pars = new string[rule.Extensions.Count];
                    for (var i = 0; i < rule.Extensions.Count; i++)
                    {
                        pars[i] = $"$rx{k}_{i}";
                        cmd.Parameters.AddWithValue(pars[i], rule.Extensions[i].ToLowerInvariant());
                    }
                    inner.Append($" AND LOWER(f.Extension) NOT IN ({string.Join(",", pars)})");
                }
                for (var i = 0; i < rule.Prefixes.Count; i++)
                {
                    var p = $"$rp{k}_{i}";
                    cmd.Parameters.AddWithValue(p, EscapeLikeForSqlite(rule.Prefixes[i]) + "%");
                    inner.Append($" AND f.Name NOT LIKE {p} ESCAPE '\\'");
                }
                sb.Append($" AND (f.RootId != {rootId} OR ({inner}))");
                k++;
            }
        }

        sb.Append("))");
        return sb.ToString();
    }

    /// <summary>Scopes with at least this many rows use the index-only substring scan.</summary>
    internal int WideScopeRows { get; init; } = 100_000;

    /// <summary>Rows in the scope, counted up to <paramref name="cap"/> (covering index; ~2 ms per 50k).</summary>
    private static async Task<long> CountScopeRowsAsync(SqliteConnection connection, IReadOnlyList<long> rootIds, int cap, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        var roots = BuildRootFilterParameters(cmd, rootIds);
        cmd.CommandText = $"SELECT count(*) FROM (SELECT 1 FROM FileIndex WHERE RootId IN ({roots}) LIMIT $cap);";
        cmd.Parameters.AddWithValue("$cap", cap);
        return (long)(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L);
    }

    private static string BuildRootFilterParameters(SqliteCommand cmd, IReadOnlyList<long> rootIds)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < rootIds.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }

            var paramName = $"$r{i}";
            sb.Append(paramName);
            cmd.Parameters.AddWithValue(paramName, rootIds[i]);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Converts a user search string into an FTS5 prefix query expression.
    /// Splits on whitespace and punctuation so part numbers like "006.0000.00231-367" or "motor_offer"
    /// safely match FTS5 unicode61 tokens with prefix matching ("006"* "0000"* "00231"* "367"*).
    /// </summary>
    private static SearchResult ReadResultRow(SqliteDataReader reader)
        => new()
        {
            Id = reader.GetInt64(0),
            Name = reader.GetString(1),
            FullPath = reader.GetString(2),
            ParentPath = reader.GetString(3),
            RootId = reader.GetInt64(4),
            RootName = reader.GetString(5),
            IsDirectory = reader.GetInt64(6) != 0,
            Extension = reader.GetString(7),
            Size = reader.IsDBNull(8) ? null : reader.GetInt64(8),
            ModifiedUtc = reader.IsDBNull(9) ? null : SQLiteIndexRepository.ParseUtcDate(reader.GetString(9)),
            Score = reader.IsDBNull(10) ? 0.0 : reader.GetDouble(10)
        };

    public static string BuildFts5MatchExpression(string? rawQuery)
    {
        if (string.IsNullOrWhiteSpace(rawQuery))
        {
            return string.Empty;
        }

        var tokens = new List<string>();
        var current = new StringBuilder();

        foreach (char c in rawQuery)
        {
            if (char.IsLetterOrDigit(c))
            {
                current.Append(c);
            }
            else if (current.Length > 0)
            {
                tokens.Add(current.ToString());
                current.Clear();
            }
        }

        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }

        if (tokens.Count == 0)
        {
            return string.Empty;
        }

        var expr = new StringBuilder();
        for (int i = 0; i < tokens.Count; i++)
        {
            if (i > 0)
            {
                expr.Append(' ');
            }

            var escaped = tokens[i].Replace("\"", "\"\"", StringComparison.Ordinal);
            expr.Append('"').Append(escaped).Append("\"*");
        }

        return expr.ToString();
    }

    private static string EscapeLikePrefix(string input)
    {
        return input
            .Replace("[", "[[]", StringComparison.Ordinal)
            .Replace("%", "[%]", StringComparison.Ordinal)
            .Replace("_", "[_]", StringComparison.Ordinal);
    }

    /// <summary>
    /// LIKE escaping for exclusion prefixes — SQLite has no [] classes; use '\'
    /// escapes together with an explicit ESCAPE '\' clause.
    /// </summary>
    private static string EscapeLikeForSqlite(string input)
    {
        return input
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
    }
    /// <summary>
    /// Autocomplete: names starting with <paramref name="prefix"/> (case- and diacritics-insensitive)
    /// within the roots. NameLower range scan first; only when that finds nothing and the prefix is
    /// plain letters/digits, an FTS prefix probe (its tokenizer strips diacritics).
    /// </summary>
    public async Task<IReadOnlyList<(string Name, DateTime? ModifiedUtc)>> FindNamesByPrefixAsync(
        string prefix,
        IReadOnlyList<long> rootIds,
        int limit,
        IReadOnlyList<string>? extensions = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(prefix) || rootIds.Count == 0 || !File.Exists(DatabasePath))
        {
            return [];
        }

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        var lower = prefix.ToLowerInvariant();
        await using (var cmd = connection.CreateCommand())
        {
            // "+RootId": keeps the planner on the NameLower range — with the RootId index it
            // scanned whole roots (300–600 ms on a 970k-row index instead of < 1 ms).
            var roots = BuildRootFilterParameters(cmd, rootIds);
            cmd.CommandText = $"""
                SELECT Name, ModifiedUtc FROM FileIndex
                WHERE NameLower >= $ql AND NameLower < $qlUpper AND +RootId IN ({roots}){OnlyExtensionsSql(cmd, extensions, "")}
                LIMIT $limit
                """;
            cmd.Parameters.AddWithValue("$ql", lower);
            cmd.Parameters.AddWithValue("$qlUpper", lower + "\U0010FFFF");
            cmd.Parameters.AddWithValue("$limit", limit);
            var hits = await ReadNameHitsAsync(cmd, prefix, cancellationToken).ConfigureAwait(false);
            if (hits.Count > 0 || !prefix.All(char.IsLetterOrDigit))
            {
                return hits;
            }
        }

        await using (var cmd = connection.CreateCommand())
        {
            var roots = BuildRootFilterParameters(cmd, rootIds);
            cmd.CommandText = $"""
                SELECT f.Name, f.ModifiedUtc
                FROM FileIndexFts JOIN FileIndex f ON f.Id = FileIndexFts.rowid
                WHERE FileIndexFts MATCH $match AND +f.RootId IN ({roots}){OnlyExtensionsSql(cmd, extensions, "f.")}
                LIMIT $limit
                """;
            cmd.Parameters.AddWithValue("$match", "Name : \"" + prefix + "\"*");
            cmd.Parameters.AddWithValue("$limit", limit);
            return await ReadNameHitsAsync(cmd, prefix, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string OnlyExtensionsSql(SqliteCommand cmd, IReadOnlyList<string>? extensions, string alias)
    {
        if (extensions is not { Count: > 0 })
        {
            return string.Empty;
        }
        var names = new List<string>();
        for (var i = 0; i < extensions.Count; i++)
        {
            names.Add($"$nameExt{i}");
            cmd.Parameters.AddWithValue($"$nameExt{i}", extensions[i].ToLowerInvariant());
        }
        return $" AND {alias}IsDirectory = 0 AND LOWER({alias}Extension) IN ({string.Join(", ", names)})";
    }

    private static async Task<List<(string Name, DateTime? ModifiedUtc)>> ReadNameHitsAsync(
        SqliteCommand cmd, string prefix, CancellationToken cancellationToken)
    {
        var hits = new List<(string Name, DateTime? ModifiedUtc)>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var name = reader.GetString(0);
            if (Search.TextFold.StartsWithFolded(name, prefix))
            {
                hits.Add((name, reader.IsDBNull(1) ? null : SQLiteIndexRepository.ParseUtcDate(reader.GetString(1))));
            }
        }
        return hits;
    }

    /// <summary>Autocomplete for <c>ext:</c>: indexed file extensions without the dot, most common first (top 200).</summary>
    public async Task<IReadOnlyList<string>> GetExtensionCountsAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(DatabasePath))
        {
            return [];
        }
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT LOWER(Extension) AS Ext, COUNT(*) AS N FROM FileIndex
            WHERE IsDirectory = 0 AND Extension IS NOT NULL AND LENGTH(Extension) > 1
            GROUP BY Ext ORDER BY N DESC, Ext LIMIT 200
            """;
        var result = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(reader.GetString(0).TrimStart('.'));
        }
        return result;
    }
}
