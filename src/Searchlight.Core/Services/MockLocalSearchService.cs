using Searchlight.Core.Models;

namespace Searchlight.Core.Services;

/// <summary>
/// Phase 1 local in-memory mock search service & root service so the Windows 11 Launcher shell
/// can be exercised immediately with zero network I/O before Phase 2 SQLite FTS5 wiring.
/// </summary>
public sealed class MockSearchRootService : ISearchRootService
{
    private readonly List<SearchRoot> _roots = SampleRoots();

    private static List<SearchRoot> SampleRoots() =>
    [
        new SearchRoot
        {
            Id = 1,
            Name = "Team Photos",
            Path = @"\\server\company\PHOTOS",
            Enabled = true,
            CreatedUtc = DateTime.UtcNow,
            Status = SearchRootStatus.Ready
        },
        new SearchRoot
        {
            Id = 2,
            Name = "CAD Drawings",
            Path = @"\\server\company\SALES\CAD\PUBLIC\DRAWINGS",
            Enabled = true,
            CreatedUtc = DateTime.UtcNow,
            Status = SearchRootStatus.Ready
        }
    ];

    public event EventHandler? RootsChanged;

    public Task<IReadOnlyList<SearchRoot>> GetAllRootsAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<SearchRoot>>(_roots.ToList());

    public Task<IReadOnlyList<SearchRoot>> GetEnabledRootsAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<SearchRoot>>(_roots.Where(r => r.Enabled).ToList());

    public Task<SearchRoot> AddRootAsync(string name, string uncPath, CancellationToken cancellationToken = default)
        => AddRootAsync(name, uncPath, string.Empty, string.Empty, cancellationToken);

    public Task<SearchRoot> AddRootAsync(
        string name,
        string uncPath,
        string excludedExtensions,
        string excludedPrefixes,
        CancellationToken cancellationToken = default)
    {
        var nextId = _roots.Count == 0 ? 1 : _roots.Max(r => r.Id) + 1;
        var root = new SearchRoot
        {
            Id = nextId,
            Name = name.Trim(),
            Path = uncPath.Trim(),
            Enabled = true,
            CreatedUtc = DateTime.UtcNow,
            Status = SearchRootStatus.Ready,
            ExcludedExtensions = excludedExtensions?.Trim() ?? string.Empty,
            ExcludedPrefixes = excludedPrefixes?.Trim() ?? string.Empty
        };
        _roots.Add(root);
        RootsChanged?.Invoke(this, EventArgs.Empty);
        return Task.FromResult(root);
    }

    public Task UpdateRootAsync(long rootId, string name, string uncPath, CancellationToken cancellationToken = default)
        => UpdateRootAsync(rootId, name, uncPath, string.Empty, string.Empty, cancellationToken);

    public Task UpdateRootAsync(
        long rootId,
        string name,
        string uncPath,
        string excludedExtensions,
        string excludedPrefixes,
        CancellationToken cancellationToken = default)
    {
        var root = _roots.FirstOrDefault(r => r.Id == rootId);
        if (root is not null)
        {
            root.Name = name.Trim();
            root.Path = uncPath.Trim();
            root.ExcludedExtensions = excludedExtensions?.Trim() ?? string.Empty;
            root.ExcludedPrefixes = excludedPrefixes?.Trim() ?? string.Empty;
            RootsChanged?.Invoke(this, EventArgs.Empty);
        }
        return Task.CompletedTask;
    }

    public Task SetRootEnabledAsync(long rootId, bool enabled, CancellationToken cancellationToken = default)
    {
        var root = _roots.FirstOrDefault(r => r.Id == rootId);
        if (root is not null)
        {
            root.Enabled = enabled;
            RootsChanged?.Invoke(this, EventArgs.Empty);
        }
        return Task.CompletedTask;
    }

    public Task UpdateRootStatusAsync(
        long rootId,
        SearchRootStatus status,
        string? errorMessage = null,
        DateTime? lastScanUtc = null,
        DateTime? lastSyncUtc = null,
        CancellationToken cancellationToken = default)
    {
        var root = _roots.FirstOrDefault(r => r.Id == rootId);
        if (root is not null)
        {
            root.Status = status;
            root.ErrorMessage = errorMessage;
            if (lastScanUtc.HasValue) root.LastScanUtc = lastScanUtc;
            if (lastSyncUtc.HasValue) root.LastSuccessfulSyncUtc = lastSyncUtc;
            RootsChanged?.Invoke(this, EventArgs.Empty);
        }
        return Task.CompletedTask;
    }

    public Task<(bool IsAccessible, string? ErrorMessage)> TestRootAccessibilityAsync(
        long rootId,
        CancellationToken cancellationToken = default)
    {
        var root = _roots.FirstOrDefault(r => r.Id == rootId);
        if (root is null)
        {
            return Task.FromResult<(bool, string?)>((false, "Root not found."));
        }

        root.Status = SearchRootStatus.Ready;
        root.ErrorMessage = null;
        RootsChanged?.Invoke(this, EventArgs.Empty);
        return Task.FromResult<(bool, string?)>((true, null));
    }

    public Task RemoveRootAsync(long rootId, CancellationToken cancellationToken = default)
    {
        _roots.RemoveAll(r => r.Id == rootId);
        RootsChanged?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }
}

public sealed class MockLocalSearchService : ISearchService
{
    private readonly ISearchRootService _rootService;
    private readonly IReadOnlyList<SearchResult> _seedResults;

    public int ResultLimit { get; set; } = 50;
    public SearchFileTypeFilter FileTypeFilter { get; set; } = SearchFileTypeFilter.All;
    public string GlobalExcludedExtensions { get; set; } = string.Empty;
    public string GlobalExcludedPrefixes { get; set; } = string.Empty;

    public MockLocalSearchService(ISearchRootService rootService)
    {
        _rootService = rootService;
        _seedResults =
        [
            new SearchResult
            {
                Id = 1,
                Name = "006.0000.00231-367",
                FullPath = @"\\server\company\PHOTOS\006.0000.00231-367",
                ParentPath = @"\\server\company\PHOTOS",
                RootId = 1,
                RootName = "Team Photos",
                IsDirectory = true,
                Extension = string.Empty,
                ModifiedUtc = new DateTime(2023, 10, 6, 14, 11, 0, DateTimeKind.Utc),
                Score = 100
            },
            new SearchResult
            {
                Id = 2,
                Name = "006.0000.00231.pdf",
                FullPath = @"\\server\company\SALES\CAD\PUBLIC\DRAWINGS\006.0000.00231.pdf",
                ParentPath = @"\\server\company\SALES\CAD\PUBLIC\DRAWINGS",
                RootId = 2,
                RootName = "CAD Drawings",
                IsDirectory = false,
                Extension = ".pdf",
                Size = 1_458_200,
                ModifiedUtc = new DateTime(2025, 8, 26, 12, 19, 0, DateTimeKind.Utc),
                Score = 95
            },
            new SearchResult
            {
                Id = 3,
                Name = "004.0247.00154B4-383 Rozdíl barvy",
                FullPath = @"\\server\company\PHOTOS\004.0247.00154B4-383 Rozdíl barvy",
                ParentPath = @"\\server\company\PHOTOS",
                RootId = 1,
                RootName = "Team Photos",
                IsDirectory = true,
                Extension = string.Empty,
                ModifiedUtc = new DateTime(2024, 4, 17, 14, 2, 0, DateTimeKind.Utc),
                Score = 90
            },
            new SearchResult
            {
                Id = 4,
                Name = "frame_drawing_ABC.dwg",
                FullPath = @"\\server\company\SALES\CAD\PUBLIC\DRAWINGS\Frames\frame_drawing_ABC.dwg",
                ParentPath = @"\\server\company\SALES\CAD\PUBLIC\DRAWINGS\Frames",
                RootId = 2,
                RootName = "CAD Drawings",
                IsDirectory = false,
                Extension = ".dwg",
                Size = 4_812_900,
                ModifiedUtc = new DateTime(2026, 1, 15, 9, 45, 0, DateTimeKind.Utc),
                Score = 88
            },
            new SearchResult
            {
                Id = 5,
                Name = "quotation_2026_001.xlsx",
                FullPath = @"\\server\company\SALES\CAD\PUBLIC\DRAWINGS\Quotations\quotation_2026_001.xlsx",
                ParentPath = @"\\server\company\SALES\CAD\PUBLIC\DRAWINGS\Quotations",
                RootId = 2,
                RootName = "CAD Drawings",
                IsDirectory = false,
                Extension = ".xlsx",
                Size = 248_120,
                ModifiedUtc = new DateTime(2026, 2, 10, 11, 30, 0, DateTimeKind.Utc),
                Score = 84
            },
            new SearchResult
            {
                Id = 6,
                Name = "motor_offer_123.pdf",
                FullPath = @"\\server\company\SALES\CAD\PUBLIC\DRAWINGS\Motors\motor_offer_123.pdf",
                ParentPath = @"\\server\company\SALES\CAD\PUBLIC\DRAWINGS\Motors",
                RootId = 2,
                RootName = "CAD Drawings",
                IsDirectory = false,
                Extension = ".pdf",
                Size = 912_400,
                ModifiedUtc = new DateTime(2026, 3, 2, 16, 10, 0, DateTimeKind.Utc),
                Score = 80
            }
        ];
    }

    public async Task<IReadOnlyList<SearchResult>> SearchAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        var enabledRoots = await _rootService.GetEnabledRootsAsync(cancellationToken).ConfigureAwait(false);
        var enabledIds = enabledRoots.Select(r => r.Id).ToList();
        return await SearchAsync(query, enabledIds, cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<SearchResult>> SearchAsync(
        string query,
        long rootId,
        CancellationToken cancellationToken = default)
    {
        return SearchAsync(query, [rootId], cancellationToken);
    }

    public Task<IReadOnlyList<SearchResult>> SearchAsync(
        string query,
        IReadOnlyList<long> enabledRootIds,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (enabledRootIds.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<SearchResult>>([]);
        }

        var rootSet = enabledRootIds.ToHashSet();
        var trimmed = query?.Trim() ?? string.Empty;

        var filtered = _seedResults
            .Where(r => rootSet.Contains(r.RootId))
            .Where(r => string.IsNullOrEmpty(trimmed)
                || r.Name.Contains(trimmed, StringComparison.OrdinalIgnoreCase)
                || r.ParentPath.Contains(trimmed, StringComparison.OrdinalIgnoreCase)
                || r.Extension.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => r.Name.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(r => r.Name.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(r => r.Score)
            .Take(50)
            .ToList();

        return Task.FromResult<IReadOnlyList<SearchResult>>(filtered);
    }

    public async Task<SearchPage> SearchPageAsync(
        string query,
        IReadOnlyList<long>? enabledRootIds,
        int offset,
        CancellationToken cancellationToken = default)
    {
        var ids = enabledRootIds
            ?? (await _rootService.GetEnabledRootsAsync(cancellationToken).ConfigureAwait(false))
                .Select(r => r.Id).ToList();
        var all = await SearchAsync(query, ids, cancellationToken).ConfigureAwait(false);
        var page = all.Skip(offset).Take(ResultLimit).ToList();
        return new SearchPage(page, all.Count > offset + ResultLimit);
    }
}
