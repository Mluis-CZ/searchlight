using System.Collections.Concurrent;
using Searchlight.Core.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Searchlight.Core.Services;

/// <summary>
/// Manages a FileSystemWatcher per enabled root.
/// Callbacks are lightweight and only enqueue change notifications.
/// FileSystemWatcher is a fast change detector, not the source of truth.
/// </summary>
public sealed class FileWatcherManager : IFileWatcherManager
{
    private readonly ISearchRootService _rootService;
    private readonly IIndexingCoordinator _indexingCoordinator;
    private readonly ILogger<FileWatcherManager> _logger;
    private readonly ConcurrentDictionary<long, FileSystemWatcher> _watchers = new();
    // Roots whose watcher couldn't start or died (share offline, SMB drop). Retried
    // periodically; when one comes back we resync it because changes were missed meanwhile.
    private readonly ConcurrentDictionary<long, SearchRoot> _failedRoots = new();
    // Start attempts still running (Directory.Exists on an offline share can block for
    // seconds) — concurrent RootsChanged refreshes must not queue duplicate attempts.
    private readonly ConcurrentDictionary<long, string> _starting = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private int _retryLoopStarted;
    private bool _disposed;

    public static readonly TimeSpan DefaultRetryInterval = TimeSpan.FromMinutes(2);
    private readonly TimeSpan _retryInterval;

    public event EventHandler<FileChangeEvent>? FileChanged;

    public FileWatcherManager(
        ISearchRootService rootService,
        IIndexingCoordinator indexingCoordinator,
        ILogger<FileWatcherManager>? logger = null,
        TimeSpan? retryInterval = null)
    {
        ArgumentNullException.ThrowIfNull(rootService);
        ArgumentNullException.ThrowIfNull(indexingCoordinator);

        _rootService = rootService;
        _indexingCoordinator = indexingCoordinator;
        _logger = logger ?? NullLogger<FileWatcherManager>.Instance;
        _retryInterval = retryInterval ?? DefaultRetryInterval;
    }

    /// <summary>Explicit (re)start: replaces an existing watcher, but never duplicates an in-flight attempt.</summary>
    public void StartWatching(SearchRoot root) => BeginStart(root, force: true);

    private readonly object _startGate = new();

    /// <summary>
    /// The decide-and-claim step runs under one lock, so concurrent RootsChanged refreshes
    /// always observe a root as exactly one of: starting, watched, failed (retry loop) or idle.
    /// Without it, a refresh could slip between "attempt failed" and "marked failed" and probe
    /// the offline share again.
    /// </summary>
    private void BeginStart(SearchRoot root, bool force)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (_disposed || !root.Enabled || string.IsNullOrWhiteSpace(root.Path))
        {
            return;
        }

        bool SamePath(string? path) => string.Equals(path, root.Path, StringComparison.OrdinalIgnoreCase);
        lock (_startGate)
        {
            if (_starting.TryGetValue(root.Id, out var inFlight) && SamePath(inFlight))
            {
                return;
            }
            // Failed roots belong to the retry loop; a changed path is a new target
            if (!force && (_watchers.ContainsKey(root.Id) ||
                           (_failedRoots.TryGetValue(root.Id, out var failed) && SamePath(failed.Path))))
            {
                return;
            }
            _starting[root.Id] = root.Path;
            _failedRoots.TryRemove(root.Id, out _);
        }

        StopWatching(root.Id);

        _ = Task.Run(() =>
        {
            try
            {
                TryCreateAndEnableWatcher(root, resyncOnSuccess: false);
            }
            finally
            {
                // Outcome (watcher added / root marked failed) is recorded before the claim is released
                lock (_startGate)
                {
                    _starting.TryRemove(new KeyValuePair<long, string>(root.Id, root.Path));
                }
            }
        });
    }

    private bool TryCreateAndEnableWatcher(SearchRoot root, bool resyncOnSuccess)
    {
        if (_disposed)
        {
            return false;
        }

        try
        {
            if (!Directory.Exists(root.Path))
            {
                _logger.LogWarning("Cannot start FileSystemWatcher for unavailable root {RootId} ({RootPath}); will retry", root.Id, root.Path);
                MarkFailed(root);
                return false;
            }

            var watcher = new FileSystemWatcher(root.Path)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName
                             | NotifyFilters.DirectoryName
                             | NotifyFilters.LastWrite
                             | NotifyFilters.Size
            };

            var rootPath = root.Path;
            watcher.Created += (_, e) => EmitChange(root.Id, rootPath, FileChangeKind.Created, e.FullPath);
            watcher.Changed += (_, e) => EmitChange(root.Id, rootPath, FileChangeKind.Changed, e.FullPath);
            watcher.Deleted += (_, e) => EmitChange(root.Id, rootPath, FileChangeKind.Deleted, e.FullPath);
            watcher.Renamed += (_, e) => EmitChange(root.Id, rootPath, FileChangeKind.Renamed, e.FullPath, e.OldFullPath);
            watcher.Error += (_, e) => OnWatcherError(root, e.GetException());

            watcher.EnableRaisingEvents = true;

            if (!_watchers.TryAdd(root.Id, watcher))
            {
                watcher.Dispose();
                return true;
            }

            _failedRoots.TryRemove(root.Id, out _);
            _logger.LogInformation("Started FileSystemWatcher for root {RootId} ({RootPath})", root.Id, root.Path);
            if (resyncOnSuccess)
            {
                // Events were lost while the watcher was down — reconcile with an incremental sync
                _logger.LogInformation("Watcher recovered for root {RootId}; running catch-up sync", root.Id);
                _ = _indexingCoordinator.SynchronizeRootAsync(root.Id);
            }
            return true;
        }
        catch (Exception ex)
        {
            // Rule 18: On watcher failure, log, preserve current index, rely on periodic sync
            _logger.LogWarning(ex, "Failed to start FileSystemWatcher for root {RootId} ({RootPath}); will retry", root.Id, root.Path);
            MarkFailed(root);
            return false;
        }
    }

    private void MarkFailed(SearchRoot root)
    {
        if (_disposed)
        {
            return;
        }
        _failedRoots[root.Id] = root;
        if (Interlocked.Exchange(ref _retryLoopStarted, 1) == 0)
        {
            _ = Task.Run(RetryLoopAsync);
        }
    }

    private async Task RetryLoopAsync()
    {
        var token = _disposeCts.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(_retryInterval, token).ConfigureAwait(false);
                foreach (var root in _failedRoots.Values.ToList())
                {
                    if (!_watchers.ContainsKey(root.Id))
                    {
                        TryCreateAndEnableWatcher(root, resyncOnSuccess: true);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void EmitChange(long rootId, string rootPath, FileChangeKind kind, string fullPath, string? oldFullPath = null)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return;
        }

        // Churn inside skipped folders (temp files, caches, our own database) never reaches the index.
        if (SystemFolderRules.IsInsideSkippedFolder(fullPath, rootPath))
        {
            if (kind == FileChangeKind.Renamed && !string.IsNullOrWhiteSpace(oldFullPath)
                && !SystemFolderRules.IsInsideSkippedFolder(oldFullPath, rootPath))
            {
                EmitChange(rootId, rootPath, FileChangeKind.Deleted, oldFullPath); // moved out of sight
            }
            return;
        }

        var change = new FileChangeEvent(rootId, kind, fullPath, oldFullPath);
        _indexingCoordinator.EnqueueChange(change);
        FileChanged?.Invoke(this, change);
    }

    private void OnWatcherError(SearchRoot root, Exception? exception)
    {
        // Rule 16 & 18: 1. log, 2. attempt restart, 3. preserve current index, 4. rely on periodic sync
        // Buffer overflow (bulk copy) or SMB connection drop: either way events were lost,
        // so the restart is followed by a catch-up incremental sync.
        _logger.LogWarning(exception, "FileSystemWatcher error on root {RootId} ({RootPath}). Restarting with catch-up sync.", root.Id, root.Path);
        StopWatching(root.Id);

        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            if (!_disposed)
            {
                TryCreateAndEnableWatcher(root, resyncOnSuccess: true); // failure → MarkFailed → retry loop
            }
        });
    }

    public void StopWatching(long rootId)
    {
        if (_watchers.TryRemove(rootId, out var existing))
        {
            try
            {
                existing.EnableRaisingEvents = false;
                existing.Dispose();
            }
            catch
            {
            }
        }
    }

    public async Task RefreshWatchersForEnabledRootsAsync(CancellationToken cancellationToken = default)
    {
        var roots = await _rootService.GetAllRootsAsync(cancellationToken).ConfigureAwait(false);
        var enabledIds = roots.Where(r => r.Enabled).Select(r => r.Id).ToHashSet();

        foreach (var existingId in _watchers.Keys.ToList())
        {
            if (!enabledIds.Contains(existingId))
            {
                StopWatching(existingId);
            }
        }
        foreach (var failedId in _failedRoots.Keys.ToList())
        {
            if (!enabledIds.Contains(failedId))
            {
                _failedRoots.TryRemove(failedId, out _);
            }
        }

        // RootsChanged fires on every status update — only idle roots get a start attempt
        foreach (var root in roots.Where(r => r.Enabled))
        {
            BeginStart(root, force: false);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _disposeCts.Cancel();
        _failedRoots.Clear();
        foreach (var id in _watchers.Keys.ToList())
        {
            StopWatching(id);
        }
    }
}
