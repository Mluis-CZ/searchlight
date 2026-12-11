using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using Searchlight.Core.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Searchlight.Core.Services;

/// <summary>
/// Owns initial scan, FileSystemWatcher change queue processing, incremental synchronization,
/// periodic synchronization (default 30 minutes), manual synchronization, and index rebuild.
/// Never blocks the UI thread or normal local search.
/// </summary>
public sealed class IndexingCoordinator : IIndexingCoordinator
{
    public const int DefaultBatchSize = 10000;
    /// <summary>Initial scans switch to bulk-load mode (no FTS triggers/index churn) past this many items.</summary>
    private const long BulkLoadThreshold = 50000;
    private const long ProgressIntervalMs = 250;
    public static readonly TimeSpan DefaultPeriodicSyncInterval = TimeSpan.FromMinutes(30);

    private readonly ISQLiteIndexRepository _indexRepository;
    private readonly ISearchRootService _rootService;
    private readonly IFileScanner _fileScanner;
    private readonly Func<string, bool> _directoryExistsChecker;
    private readonly ILogger<IndexingCoordinator> _logger;
    private readonly ContentIndexer? _contentIndexer;
    private readonly int _batchSize;
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _rootLocks = new();
    private readonly ConcurrentDictionary<long, CancellationTokenSource> _activeRootCts = new();
    private readonly Channel<FileChangeEvent> _changeChannel;
    private readonly CancellationTokenSource _disposeCts = new();
    private long _progressSequence;
    private readonly Task _changeConsumerTask;

    private CancellationTokenSource? _periodicSyncCts;
    private bool _disposed;

    public event EventHandler<IndexingProgressEventArgs>? IndexingProgressChanged;

    public IndexingCoordinator(
        ISQLiteIndexRepository indexRepository,
        ISearchRootService rootService,
        IFileScanner fileScanner,
        int batchSize = DefaultBatchSize,
        Func<string, bool>? directoryExistsChecker = null,
        ILogger<IndexingCoordinator>? logger = null,
        ContentIndexer? contentIndexer = null)
    {
        ArgumentNullException.ThrowIfNull(indexRepository);
        ArgumentNullException.ThrowIfNull(rootService);
        ArgumentNullException.ThrowIfNull(fileScanner);

        _indexRepository = indexRepository;
        _rootService = rootService;
        _fileScanner = fileScanner;
        _batchSize = Math.Max(1, batchSize);
        _directoryExistsChecker = directoryExistsChecker ?? Directory.Exists;
        _logger = logger ?? NullLogger<IndexingCoordinator>.Instance;
        _contentIndexer = contentIndexer;

        _changeChannel = Channel.CreateUnbounded<FileChangeEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        _changeConsumerTask = Task.Run(() => ProcessChangeQueueLoopAsync(_disposeCts.Token));
    }

    public void EnqueueChange(FileChangeEvent changeEvent)
    {
        if (_disposed || changeEvent is null || string.IsNullOrWhiteSpace(changeEvent.FullPath))
        {
            return;
        }

        _changeChannel.Writer.TryWrite(changeEvent);
    }

    public void StartPeriodicSync(TimeSpan? interval = null)
    {
        StopPeriodicSync();

        var effectiveInterval = interval is { TotalMilliseconds: > 0 }
            ? interval.Value
            : DefaultPeriodicSyncInterval;

        _periodicSyncCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        var token = _periodicSyncCts.Token;

        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    // Jittered so many PCs started together don't all rescan the file server in lockstep
                    await Task.Delay(JitteredInterval(effectiveInterval, Random.Shared.NextDouble()), token).ConfigureAwait(false);
                    await SynchronizeAllEnabledRootsAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Periodic sync cycle encountered an error.");
                }
            }
        }, token);
    }

    /// <summary>±15% of the interval; <paramref name="unitRandom"/> in [0,1). Average stays at the configured interval.</summary>
    public static TimeSpan JitteredInterval(TimeSpan interval, double unitRandom)
        => TimeSpan.FromMilliseconds(interval.TotalMilliseconds * (0.85 + 0.30 * Math.Clamp(unitRandom, 0, 1)));

    public void StopPeriodicSync()
    {
        _periodicSyncCts?.Cancel();
        _periodicSyncCts?.Dispose();
        _periodicSyncCts = null;
    }

    public async Task SynchronizeAllEnabledRootsAsync(CancellationToken cancellationToken = default)
    {
        var roots = await _rootService.GetAllRootsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var root in roots.Where(r => r.Enabled))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // Rule 17 & 18: One failed root must never stop other roots
                await SynchronizeRootAsync(root.Id, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Isolated root sync failure on root {RootId} ({RootName})", root.Id, root.Name);
            }
        }
    }

    public Task StartInitialScanAsync(long rootId, CancellationToken cancellationToken = default)
        => ExecuteFullOrRebuildScanAsync(rootId, clearExistingBeforeScan: false, preemptExisting: false, cancellationToken);

    public Task RebuildRootIndexAsync(long rootId, CancellationToken cancellationToken = default)
        => ExecuteFullOrRebuildScanAsync(rootId, clearExistingBeforeScan: true, preemptExisting: true, cancellationToken);

    /// <summary>
    /// Incremental synchronization (Spec Section 15):
    /// unchanged -> skip, changed -> update, new -> insert, missing -> delete.
    /// Preserves local index if the network root is temporarily unavailable.
    /// </summary>
    public async Task SynchronizeRootAsync(long rootId, CancellationToken cancellationToken = default)
    {
        var rootLock = _rootLocks.GetOrAdd(rootId, static _ => new SemaphoreSlim(1, 1));
        if (!await rootLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            _logger.LogInformation("Sync/scan already running for root {RootId}; skipping.", rootId);
            return;
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        _activeRootCts[rootId] = linkedCts;
        var token = linkedCts.Token;

        try
        {
            var root = await _indexRepository.GetRootByIdAsync(rootId, token).ConfigureAwait(false);
            if (root is null)
            {
                return;
            }

            if (!await IsRootAccessibleAsync(root, token).ConfigureAwait(false))
            {
                await MarkRootUnavailablePreservingIndexAsync(root, token).ConfigureAwait(false);
                return;
            }

            var sw = Stopwatch.StartNew();
            await _rootService.UpdateRootStatusAsync(
                root.Id,
                SearchRootStatus.Syncing,
                errorMessage: null,
                cancellationToken: token).ConfigureAwait(false);

            RaiseProgress(root.Id, root.Name, 0, SearchRootStatus.Syncing, 0);

            var stageSw = Stopwatch.StartNew();
            var existingMap = await _indexRepository.GetRootMetadataMapAsync(root.Id, token).ConfigureAwait(false);
            var mapLoadMs = stageSw.ElapsedMilliseconds;
            var upsertBatch = new List<FileIndexEntry>(_batchSize);
            long changedOrInsertedCount = 0;
            long scannedCount = 0;
            long upsertMs = 0;
            long nextProgressMs = 0;
            stageSw.Restart();

            await foreach (var entry in _fileScanner.EnumerateRootAsync(root, token).ConfigureAwait(false))
            {
                scannedCount++;

                // Remove-as-we-go: whatever is left in the map afterwards was deleted on disk
                // (one hash lookup per entry instead of a lookup + a second 855k-entry set).
                var known = existingMap.Remove(entry.FullPath, out var existing);
                if (!known || !IsMetadataUnchanged(existing!, entry))
                {
                    // changed -> update, new -> insert
                    upsertBatch.Add(entry);
                    if (upsertBatch.Count >= _batchSize)
                    {
                        var upsertStart = stageSw.ElapsedMilliseconds;
                        await _indexRepository.UpsertBatchAsync(upsertBatch, token).ConfigureAwait(false);
                        upsertMs += stageSw.ElapsedMilliseconds - upsertStart;
                        changedOrInsertedCount += upsertBatch.Count;
                        upsertBatch.Clear();
                    }
                }

                // Progress ~4x per second instead of every 250 items (was ~3,400 UI updates per sync)
                if (stageSw.ElapsedMilliseconds >= nextProgressMs)
                {
                    nextProgressMs = stageSw.ElapsedMilliseconds + ProgressIntervalMs;
                    RaiseProgress(root.Id, root.Name, scannedCount, SearchRootStatus.Syncing, sw.Elapsed.TotalMilliseconds);
                }
            }

            if (upsertBatch.Count > 0)
            {
                var upsertStart = stageSw.ElapsedMilliseconds;
                await _indexRepository.UpsertBatchAsync(upsertBatch, token).ConfigureAwait(false);
                upsertMs += stageSw.ElapsedMilliseconds - upsertStart;
                changedOrInsertedCount += upsertBatch.Count;
                upsertBatch.Clear();
            }
            var scanMs = stageSw.ElapsedMilliseconds - upsertMs;
            stageSw.Restart();

            // missing -> delete (batched): the entries never seen during the walk
            var missingPaths = existingMap.Keys.ToList();
            for (int i = 0; i < missingPaths.Count; i += _batchSize)
            {
                var slice = missingPaths.GetRange(i, Math.Min(_batchSize, missingPaths.Count - i));
                await _indexRepository.DeleteByFullPathsAsync(slice, token).ConfigureAwait(false);
            }
            var deleteMs = stageSw.ElapsedMilliseconds;

            sw.Stop();
            Trace.WriteLine(
                $"[SyncPerf] '{root.Name}' scanned={scannedCount} upserted={changedOrInsertedCount} deleted={missingPaths.Count} " +
                $"mapLoad={mapLoadMs}ms scan+compare={scanMs}ms upsert={upsertMs}ms delete={deleteMs}ms total={sw.ElapsedMilliseconds}ms");
            var nowUtc = DateTime.UtcNow;
            var totalIndexed = await _indexRepository.GetIndexedItemCountAsync(root.Id, token).ConfigureAwait(false);

            await _rootService.UpdateRootStatusAsync(
                root.Id,
                SearchRootStatus.Ready,
                errorMessage: null,
                lastSyncUtc: nowUtc,
                cancellationToken: token).ConfigureAwait(false);

            RaiseProgress(root.Id, root.Name, totalIndexed, SearchRootStatus.Ready, sw.Elapsed.TotalMilliseconds);
            _contentIndexer?.Enqueue(root); // text inside files, after the names are current
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && linkedCts.IsCancellationRequested)
        {
            // Preempted by an explicit Rebuild request on the same root
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error synchronizing root {RootId}", rootId);
            await _rootService.UpdateRootStatusAsync(
                rootId,
                SearchRootStatus.Error,
                errorMessage: ex.Message,
                cancellationToken: CancellationToken.None).ConfigureAwait(false);
            RaiseProgress(rootId, $"Root #{rootId}", 0, SearchRootStatus.Error, 0, ex.Message);
        }
        finally
        {
            _activeRootCts.TryRemove(new KeyValuePair<long, CancellationTokenSource>(rootId, linkedCts));
            rootLock.Release();
        }
    }

    private static bool IsMetadataUnchanged(IndexedFileMetadata existing, FileIndexEntry current)
    {
        if (existing.IsDirectory != current.IsDirectory)
        {
            return false;
        }

        if (!existing.IsDirectory && existing.Size != current.Size)
        {
            return false;
        }

        if (existing.ModifiedUtc.HasValue && current.ModifiedUtc.HasValue)
        {
            var diffSeconds = Math.Abs((existing.ModifiedUtc.Value - current.ModifiedUtc.Value).TotalSeconds);
            return diffSeconds < 1.0;
        }

        return existing.ModifiedUtc == current.ModifiedUtc;
    }

    private async Task ExecuteFullOrRebuildScanAsync(
        long rootId,
        bool clearExistingBeforeScan,
        bool preemptExisting,
        CancellationToken cancellationToken)
    {
        var rootLock = _rootLocks.GetOrAdd(rootId, static _ => new SemaphoreSlim(1, 1));
        if (preemptExisting)
        {
            if (_activeRootCts.TryGetValue(rootId, out var activeCts))
            {
                try { activeCts.Cancel(); } catch { }
            }
            await rootLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (!await rootLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            _logger.LogInformation("Scan/sync already in progress for root {RootId}; skipping duplicate request.", rootId);
            return;
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        _activeRootCts[rootId] = linkedCts;
        var token = linkedCts.Token;

        try
        {
            var root = await _indexRepository.GetRootByIdAsync(rootId, token).ConfigureAwait(false);
            if (root is null)
            {
                return;
            }

            if (!await IsRootAccessibleAsync(root, token).ConfigureAwait(false))
            {
                await MarkRootUnavailablePreservingIndexAsync(root, token).ConfigureAwait(false);
                return;
            }

            var sw = Stopwatch.StartNew();

            await _rootService.UpdateRootStatusAsync(
                root.Id,
                SearchRootStatus.Scanning,
                errorMessage: null,
                cancellationToken: token).ConfigureAwait(false);

            RaiseProgress(root.Id, root.Name, 0, SearchRootStatus.Scanning, 0);

            long clearMs = 0;
            long upsertMs = 0;
            long bulkMs = 0;
            long totalProcessed = 0;
            // Rebuilds always bulk-load; initial scans switch once they're clearly large
            // (bulk beats trigger-driven writes only past ~50k rows — below that the
            // fixed recreate-indexes + FTS-rebuild cost isn't worth paying).
            var bulkLoad = clearExistingBeforeScan;
            if (bulkLoad)
            {
                await _indexRepository.BeginBulkIndexLoadAsync(token).ConfigureAwait(false);
            }

            try
            {
                if (clearExistingBeforeScan)
                {
                    await _indexRepository.DeleteByRootIdAsync(root.Id, token).ConfigureAwait(false);
                    clearMs = sw.ElapsedMilliseconds;
                }

                var batch = new List<FileIndexEntry>(_batchSize);
                long nextProgressMs = 0;

                await foreach (var entry in _fileScanner.EnumerateRootAsync(root, token).ConfigureAwait(false))
                {
                    batch.Add(entry);
                    if (batch.Count >= _batchSize)
                    {
                        var upsertStart = sw.ElapsedMilliseconds;
                        await _indexRepository.UpsertBatchAsync(batch, token).ConfigureAwait(false);
                        upsertMs += sw.ElapsedMilliseconds - upsertStart;
                        totalProcessed += batch.Count;
                        batch.Clear();
                        RaiseProgress(root.Id, root.Name, totalProcessed, SearchRootStatus.Scanning, sw.Elapsed.TotalMilliseconds);
                    }

                    if (!bulkLoad && totalProcessed >= BulkLoadThreshold)
                    {
                        await _indexRepository.BeginBulkIndexLoadAsync(token).ConfigureAwait(false);
                        bulkLoad = true;
                    }

                    if (sw.ElapsedMilliseconds >= nextProgressMs)
                    {
                        nextProgressMs = sw.ElapsedMilliseconds + ProgressIntervalMs;
                        RaiseProgress(root.Id, root.Name, totalProcessed + batch.Count, SearchRootStatus.Scanning, sw.Elapsed.TotalMilliseconds);
                    }
                }

                if (batch.Count > 0)
                {
                    var upsertStart = sw.ElapsedMilliseconds;
                    await _indexRepository.UpsertBatchAsync(batch, token).ConfigureAwait(false);
                    upsertMs += sw.ElapsedMilliseconds - upsertStart;
                    totalProcessed += batch.Count;
                    batch.Clear();
                }
            }
            finally
            {
                if (bulkLoad)
                {
                    // Always restore triggers/indexes + rebuild FTS, even on cancel —
                    // a partial but consistent index beats rows invisible to search.
                    var bulkStart = sw.ElapsedMilliseconds;
                    await _indexRepository.EndBulkIndexLoadAsync(CancellationToken.None).ConfigureAwait(false);
                    bulkMs = sw.ElapsedMilliseconds - bulkStart;
                }
            }

            sw.Stop();
            Trace.WriteLine(
                $"[SyncPerf] scan '{root.Name}' indexed={totalProcessed} clear={clearMs}ms upsert={upsertMs}ms " +
                $"bulkRestore={bulkMs}ms walk(other)={sw.ElapsedMilliseconds - upsertMs - clearMs - bulkMs}ms total={sw.ElapsedMilliseconds}ms");
            var completedUtc = DateTime.UtcNow;

            await _rootService.UpdateRootStatusAsync(
                root.Id,
                SearchRootStatus.Ready,
                errorMessage: null,
                lastScanUtc: completedUtc,
                lastSyncUtc: completedUtc,
                cancellationToken: token).ConfigureAwait(false);

            RaiseProgress(root.Id, root.Name, totalProcessed, SearchRootStatus.Ready, sw.Elapsed.TotalMilliseconds);
            _contentIndexer?.Enqueue(root); // text inside files, after the names are current
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && linkedCts.IsCancellationRequested)
        {
            // Preempted by a newer explicit Rebuild request
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error while indexing root {RootId}", rootId);
            await _rootService.UpdateRootStatusAsync(
                rootId,
                SearchRootStatus.Error,
                errorMessage: ex.Message,
                cancellationToken: CancellationToken.None).ConfigureAwait(false);
            RaiseProgress(rootId, $"Root #{rootId}", 0, SearchRootStatus.Error, 0, ex.Message);
        }
        finally
        {
            _activeRootCts.TryRemove(new KeyValuePair<long, CancellationTokenSource>(rootId, linkedCts));
            rootLock.Release();
        }
    }

    private async Task ProcessChangeQueueLoopAsync(CancellationToken cancellationToken)
    {
        var reader = _changeChannel.Reader;
        var pendingEvents = new List<FileChangeEvent>(128);

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (!await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    break;
                }

                // Coalesce burst of watcher events into one SQLite transaction
                await Task.Delay(75, cancellationToken).ConfigureAwait(false);

                pendingEvents.Clear();
                while (reader.TryRead(out var evt))
                {
                    pendingEvents.Add(evt);
                    if (pendingEvents.Count >= _batchSize)
                    {
                        break;
                    }
                }

                if (pendingEvents.Count > 0)
                {
                    await ApplyChangeBatchAsync(pendingEvents, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error processing FileSystemWatcher change batch.");
            }
        }
    }

    private async Task ApplyChangeBatchAsync(IReadOnlyList<FileChangeEvent> events, CancellationToken cancellationToken)
    {
        var pathsToDelete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entriesToUpsert = new Dictionary<string, FileIndexEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var evt in events)
        {
            if (evt.Kind == FileChangeKind.Deleted)
            {
                entriesToUpsert.Remove(evt.FullPath);
                pathsToDelete.Add(evt.FullPath);
            }
            else if (evt.Kind == FileChangeKind.Renamed)
            {
                if (!string.IsNullOrWhiteSpace(evt.OldFullPath))
                {
                    entriesToUpsert.Remove(evt.OldFullPath);
                    pathsToDelete.Add(evt.OldFullPath);
                }

                var entry = TryCreateEntryFromPath(evt.RootId, evt.FullPath);
                if (entry is not null)
                {
                    pathsToDelete.Remove(evt.FullPath);
                    entriesToUpsert[evt.FullPath] = entry;
                }
            }
            else
            {
                var entry = TryCreateEntryFromPath(evt.RootId, evt.FullPath);
                if (entry is not null)
                {
                    pathsToDelete.Remove(evt.FullPath);
                    entriesToUpsert[evt.FullPath] = entry;
                }
            }
        }

        if (pathsToDelete.Count > 0)
        {
            await _indexRepository.DeleteByFullPathsAsync(pathsToDelete.ToList(), cancellationToken).ConfigureAwait(false);
        }

        if (entriesToUpsert.Count > 0)
        {
            await _indexRepository.UpsertBatchAsync(entriesToUpsert.Values.ToList(), cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task ReconcileStaleItemAsync(long rootId, string fullPath, CancellationToken cancellationToken = default)
    {
        if (File.Exists(fullPath) || Directory.Exists(fullPath))
        {
            return; // transient failure (locked/offline) — not actually stale
        }

        _logger.LogInformation("Stale result {Path} (root {RootId}); removing and re-reading parent folder", fullPath, rootId);
        await _indexRepository.DeleteSubtreeAsync(fullPath, cancellationToken).ConfigureAwait(false);

        var parent = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
        {
            return;
        }

        var root = await _indexRepository.GetRootByIdAsync(rootId, cancellationToken).ConfigureAwait(false);
        var entries = new List<FileIndexEntry>();
        try
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(parent))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = TryCreateEntryFromPath(rootId, path);
                if (entry is not null && (root is null || entry.IsDirectory || !root.ShouldExcludeFile(entry.Name)))
                {
                    entries.Add(entry);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not re-read parent folder {Folder}", parent);
        }

        if (entries.Count > 0)
        {
            await _indexRepository.UpsertBatchAsync(entries, cancellationToken).ConfigureAwait(false);
        }
    }

    private static FileIndexEntry? TryCreateEntryFromPath(long rootId, string fullPath)
    {
        try
        {
            if (Directory.Exists(fullPath))
            {
                var dirInfo = new DirectoryInfo(fullPath);
                return new FileIndexEntry
                {
                    RootId = rootId,
                    Name = dirInfo.Name,
                    FullPath = dirInfo.FullName,
                    ParentPath = dirInfo.Parent?.FullName ?? string.Empty,
                    IsDirectory = true,
                    Extension = string.Empty,
                    Size = null,
                    CreatedUtc = dirInfo.CreationTimeUtc,
                    ModifiedUtc = dirInfo.LastWriteTimeUtc,
                    LastIndexedUtc = DateTime.UtcNow
                };
            }

            if (File.Exists(fullPath))
            {
                var fileInfo = new FileInfo(fullPath);
                if (FileScanner.ShouldExcludeFileName(fileInfo.Name))
                {
                    return null;
                }

                return new FileIndexEntry
                {
                    RootId = rootId,
                    Name = fileInfo.Name,
                    FullPath = fileInfo.FullName,
                    ParentPath = fileInfo.DirectoryName ?? string.Empty,
                    IsDirectory = false,
                    Extension = fileInfo.Extension,
                    Size = fileInfo.Length,
                    CreatedUtc = fileInfo.CreationTimeUtc,
                    ModifiedUtc = fileInfo.LastWriteTimeUtc,
                    LastIndexedUtc = DateTime.UtcNow
                };
            }
        }
        catch
        {
            // Ignore transient locks or disappearing files during watcher processing
        }

        return null;
    }

    private async Task<bool> IsRootAccessibleAsync(SearchRoot root, CancellationToken cancellationToken)
    {
        try
        {
            return await Task.Run(() => _directoryExistsChecker(root.Path), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Accessibility check failed for root {RootId} ({RootPath})", root.Id, root.Path);
            return false;
        }
    }

    private async Task MarkRootUnavailablePreservingIndexAsync(SearchRoot root, CancellationToken cancellationToken)
    {
        var unavailableMsg = $"Path unavailable: {root.Path}. Local index preserved.";
        _logger.LogWarning("Root {RootId} '{RootName}' unavailable ({RootPath}); keeping {Count} indexed items", root.Id, root.Name, root.Path, root.IndexedItemCount);
        await _rootService.UpdateRootStatusAsync(
            root.Id,
            SearchRootStatus.Unavailable,
            errorMessage: unavailableMsg,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        RaiseProgress(root.Id, root.Name, root.IndexedItemCount, SearchRootStatus.Unavailable, 0, unavailableMsg);
    }

    private void RaiseProgress(
        long rootId,
        string rootName,
        long processedItems,
        SearchRootStatus status,
        double elapsedMs,
        string? errorMessage = null)
    {
        IndexingProgressChanged?.Invoke(
            this,
            new IndexingProgressEventArgs(
                rootId, rootName, processedItems, status, elapsedMs, errorMessage,
                Interlocked.Increment(ref _progressSequence)));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopPeriodicSync();
        _changeChannel.Writer.TryComplete();
        _disposeCts.Cancel();
        _disposeCts.Dispose();
    }
}
