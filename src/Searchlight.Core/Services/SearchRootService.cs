using Searchlight.Core.Models;

namespace Searchlight.Core.Services;

public sealed class SearchRootService : ISearchRootService
{
    private readonly ISQLiteIndexRepository _indexRepository;
    private readonly Func<string, bool> _directoryAccessibilityChecker;

    public event EventHandler? RootsChanged;

    public SearchRootService(
        ISQLiteIndexRepository indexRepository,
        Func<string, bool>? directoryAccessibilityChecker = null)
    {
        ArgumentNullException.ThrowIfNull(indexRepository);
        _indexRepository = indexRepository;
        _directoryAccessibilityChecker = directoryAccessibilityChecker ?? Directory.Exists;
    }

    public Task<IReadOnlyList<SearchRoot>> GetAllRootsAsync(CancellationToken cancellationToken = default)
        => _indexRepository.GetRootsAsync(cancellationToken);

    public async Task<IReadOnlyList<SearchRoot>> GetEnabledRootsAsync(CancellationToken cancellationToken = default)
    {
        var roots = await _indexRepository.GetRootsAsync(cancellationToken).ConfigureAwait(false);
        return roots.Where(r => r.Enabled).ToList();
    }

    public Task<SearchRoot> AddRootAsync(string name, string uncPath, CancellationToken cancellationToken = default)
        => AddRootAsync(name, uncPath, string.Empty, string.Empty, cancellationToken);

    public async Task<SearchRoot> AddRootAsync(
        string name,
        string uncPath,
        string excludedExtensions,
        string excludedPrefixes,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(uncPath);

        var root = new SearchRoot
        {
            Name = name.Trim(),
            Path = NormalizeRootPath(uncPath),
            Enabled = true,
            CreatedUtc = DateTime.UtcNow,
            Status = SearchRootStatus.Pending,
            ExcludedExtensions = excludedExtensions?.Trim() ?? string.Empty,
            ExcludedPrefixes = excludedPrefixes?.Trim() ?? string.Empty
        };

        var inserted = await _indexRepository.InsertRootAsync(root, cancellationToken).ConfigureAwait(false);
        RootsChanged?.Invoke(this, EventArgs.Empty);
        return inserted;
    }

    public Task UpdateRootAsync(long rootId, string name, string uncPath, CancellationToken cancellationToken = default)
        => UpdateRootAsync(rootId, name, uncPath, string.Empty, string.Empty, cancellationToken);

    public async Task UpdateRootAsync(
        long rootId,
        string name,
        string uncPath,
        string excludedExtensions,
        string excludedPrefixes,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(uncPath);

        await _indexRepository.UpdateRootAsync(
            rootId,
            name.Trim(),
            NormalizeRootPath(uncPath),
            excludedExtensions?.Trim() ?? string.Empty,
            excludedPrefixes?.Trim() ?? string.Empty,
            cancellationToken).ConfigureAwait(false);
        RootsChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task SetRootEnabledAsync(long rootId, bool enabled, CancellationToken cancellationToken = default)
    {
        await _indexRepository.SetRootEnabledAsync(rootId, enabled, cancellationToken).ConfigureAwait(false);
        RootsChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task UpdateRootStatusAsync(
        long rootId,
        SearchRootStatus status,
        string? errorMessage = null,
        DateTime? lastScanUtc = null,
        DateTime? lastSyncUtc = null,
        CancellationToken cancellationToken = default)
    {
        await _indexRepository.UpdateRootStatusAsync(rootId, status, errorMessage, lastScanUtc, lastSyncUtc, cancellationToken).ConfigureAwait(false);
        RootsChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<(bool IsAccessible, string? ErrorMessage)> TestRootAccessibilityAsync(
        long rootId,
        CancellationToken cancellationToken = default)
    {
        var root = await _indexRepository.GetRootByIdAsync(rootId, cancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return (false, "Root configuration not found.");
        }

        // Run directory check on background thread so UI thread is never blocked (Rule 27)
        bool accessible;
        string? error = null;
        try
        {
            accessible = await Task.Run(() => _directoryAccessibilityChecker(root.Path), cancellationToken).ConfigureAwait(false);
            if (!accessible)
            {
                error = $"Network or directory path is currently unreachable: {root.Path}";
            }
        }
        catch (Exception ex)
        {
            accessible = false;
            error = ex.Message;
        }

        var nextStatus = accessible ? SearchRootStatus.Ready : SearchRootStatus.Unavailable;
        // Rule 19 & 21: Network failure marks root Unavailable and preserves existing local index
        await _indexRepository.UpdateRootStatusAsync(rootId, nextStatus, error, cancellationToken: cancellationToken).ConfigureAwait(false);
        RootsChanged?.Invoke(this, EventArgs.Empty);

        return (accessible, error);
    }

    public async Task RemoveRootAsync(long rootId, CancellationToken cancellationToken = default)
    {
        // Rule 6: Removing a root removes only local index/configuration. Never delete source files.
        await _indexRepository.DeleteRootAndIndexAsync(rootId, cancellationToken).ConfigureAwait(false);
        RootsChanged?.Invoke(this, EventArgs.Empty);
    }

    public static string NormalizeRootPath(string path)
    {
        var trimmed = path.Trim();
        if (trimmed.Length > 3 && trimmed.EndsWith('\\'))
        {
            trimmed = trimmed.TrimEnd('\\');
        }
        return trimmed;
    }
}
