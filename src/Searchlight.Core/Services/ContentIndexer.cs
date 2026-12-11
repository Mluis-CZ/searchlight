using System.Collections.Concurrent;
using System.Diagnostics;
using Searchlight.Core.Content;
using Searchlight.Core.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Searchlight.Core.Services;

/// <summary>
/// Background text extraction for locations with <see cref="SearchRoot.IndexContent"/> on. Queued by
/// <see cref="IndexingCoordinator"/> after a successful sync; works one file at a time on a single
/// below-normal-priority thread, newest files first, and writes in small batches through
/// <see cref="ISQLiteIndexRepository"/>. Searching never opens a file: it only reads FileContentFts.
/// </summary>
public sealed class ContentIndexer : IDisposable
{
    public const int BatchSize = 25;

    private readonly ISQLiteIndexRepository _repository;
    private readonly ILogger _logger;
    private readonly Func<string, string, long?, CancellationToken, ExtractedContent> _extract;
    private readonly BlockingCollection<SearchRoot> _queue = new();
    private readonly ConcurrentDictionary<long, byte> _queued = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Thread? _worker;

    /// <summary>Raised after each saved batch (UI refreshes its "text indexed" count).</summary>
    public event EventHandler? ContentIndexed;

    public ContentIndexer(
        ISQLiteIndexRepository repository,
        ILogger? logger = null,
        Func<string, string, long?, CancellationToken, ExtractedContent>? extract = null,
        bool startWorker = true)
    {
        ArgumentNullException.ThrowIfNull(repository);
        _repository = repository;
        _logger = logger ?? NullLogger.Instance;
        _extract = extract ?? ContentTextExtractor.Extract;

        if (startWorker)
        {
            _worker = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
                Name = "Searchlight content indexer"
            };
            _worker.Start();
        }
    }

    /// <summary>Queues a location for a text pass (ignored if it is already queued or text indexing is off).</summary>
    public void Enqueue(SearchRoot root)
    {
        if (!root.IndexContent || _disposeCts.IsCancellationRequested || !_queued.TryAdd(root.Id, 0))
        {
            return;
        }
        _queue.Add(root);
    }

    private void WorkerLoop()
    {
        try
        {
            foreach (var root in _queue.GetConsumingEnumerable(_disposeCts.Token))
            {
                _queued.TryRemove(root.Id, out _);
                try
                {
                    RunRootAsync(root, _disposeCts.Token).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Content indexing failed for root {RootId}", root.Id);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Indexes every pending file of one location. Returns how many files were processed.</summary>
    public async Task<int> RunRootAsync(SearchRoot root, CancellationToken cancellationToken)
    {
        if (!root.IndexContent)
        {
            return 0;
        }

        var sw = Stopwatch.StartNew();
        var processed = 0;
        var indexed = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            var pending = await _repository.GetPendingContentAsync(
                root.Id, ContentTextExtractor.SupportedExtensions, BatchSize, cancellationToken).ConfigureAwait(false);
            if (pending.Count == 0)
            {
                break;
            }

            var records = new List<ContentRecord>(pending.Count);
            var stopRoot = false;
            foreach (var item in pending)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ExtractedContent result;
                try
                {
                    result = _extract(item.FullPath, item.Extension, item.Size, cancellationToken);
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException)
                {
                    // Gone or not readable for this user: remember it until the file changes (sync drops gone files)
                    result = ExtractedContent.Empty(ContentStatus.Failed);
                }
                catch (IOException ex)
                {
                    // Share unreachable or file locked: keep it pending and try again after the next sync
                    _logger.LogInformation("Content indexing paused for root {RootId}: {Message}", root.Id, ex.Message);
                    stopRoot = true;
                    break;
                }

                records.Add(new ContentRecord(item.FullPath, item.ModifiedUtc, item.Size, result.Status, result.Text));
                if (result.Status == ContentStatus.Indexed)
                {
                    indexed++;
                }
            }

            await _repository.SaveContentBatchAsync(records, cancellationToken).ConfigureAwait(false);
            processed += records.Count;
            if (records.Count > 0)
            {
                ContentIndexed?.Invoke(this, EventArgs.Empty);
            }
            if (stopRoot)
            {
                break;
            }
        }

        if (processed > 0)
        {
            var purged = await _repository.PurgeOrphanContentAsync(cancellationToken).ConfigureAwait(false);
            Trace.WriteLine($"[ContentPerf] '{root.Name}' processed={processed} withText={indexed} purged={purged} total={sw.ElapsedMilliseconds}ms");
        }
        return processed;
    }

    public void Dispose()
    {
        _disposeCts.Cancel();
        _queue.CompleteAdding();
        _worker?.Join(TimeSpan.FromSeconds(2));
        _disposeCts.Dispose();
    }
}
