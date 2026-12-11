using System.IO.Enumeration;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Searchlight.Core.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Searchlight.Core.Services;

/// <summary>
/// Resilient recursive metadata-only scanner for a single SearchRoot.
/// Never reads file contents. Tolerates inaccessible directories, permission errors,
/// broken symlinks/reparse points, Windows Server Data Deduplication stubs, and disappearing files.
/// </summary>
public sealed class FileScanner : IFileScanner
{
    /// <summary>Noise file names that are never indexed.</summary>
    private static readonly HashSet<string> ExcludedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "thumbs.db", "ehthumbs.db", "desktop.ini", ".ds_store", "ntuser.dat", "ntuser.ini"
    };

    /// <summary>Partial/lock/temp download artifacts that are never indexed.</summary>
    private static readonly HashSet<string> ExcludedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".tmp", ".temp", ".part", ".partial", ".crdownload", ".download"
    };

    /// <summary>Returns true for files that must never enter the index (temp locks, thumbs caches, OS files).</summary>
    public static bool ShouldExcludeFileName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return true;
        }

        // Microsoft Office/Windows temp lock files (e.g. ~$report.xlsx)
        if (name.StartsWith("~$", StringComparison.Ordinal))
        {
            return true;
        }

        return ExcludedFileNames.Contains(name) || ExcludedExtensions.Contains(Path.GetExtension(name));
    }

    private readonly ILogger<FileScanner> _logger;

    public FileScanner(ILogger<FileScanner>? logger = null)
    {
        _logger = logger ?? NullLogger<FileScanner>.Instance;
    }

    /// <summary>
    /// Walk directories with several workers (work-queue per directory). Same entries as
    /// the sequential walker, in a different order. Default on.
    /// </summary>
    public bool ParallelEnumeration { get; init; } = true;

    /// <summary>Worker count; 0 = auto (8 for UNC shares — latency-bound, 4 for local disks).</summary>
    public int MaxParallelism { get; init; }

    private const int MaxDepth = 64;

    private static EnumerationOptions CreateOptions(bool recurse) => new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = recurse,
        ReturnSpecialDirectories = false,
        // CRITICAL: AttributesToSkip MUST be 0 (None) — see ProduceEntries.
        AttributesToSkip = 0,
        MaxRecursionDepth = MaxDepth,
        BufferSize = 65536
    };

    /// <summary>
    /// Parallel walk: a shared queue of directories; each worker lists ONE directory
    /// (non-recursive), emits its entries and queues its subdirectories. Balances well
    /// even when one subtree (e.g. AppData) holds most of the files. Dedicated threads
    /// (not the ThreadPool) because writes to the bounded channel may block.
    /// </summary>
    private void ProduceEntriesParallel(
        SearchRoot root,
        ChannelWriter<FileIndexEntry> writer,
        CancellationToken cancellationToken)
    {
        var workers = MaxParallelism > 0
            ? MaxParallelism
            : root.Path.StartsWith(@"\\", StringComparison.Ordinal) ? 8 : 4;
        var queue = new System.Collections.Concurrent.ConcurrentQueue<(string Path, int Depth)>();
        using var available = new SemaphoreSlim(0);
        var outstanding = 1;
        var finished = false;
        Exception? rootFailure = null;
        var nowUtc = DateTime.UtcNow;
        var options = CreateOptions(recurse: false);

        queue.Enqueue((root.Path, 0));
        available.Release();

        void Worker()
        {
            // Background work: never compete with the launcher UI for CPU
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            var subdirectories = new List<string>();
            while (true)
            {
                available.Wait(cancellationToken);
                if (Volatile.Read(ref finished) || !queue.TryDequeue(out var dir))
                {
                    return;
                }

                try
                {
                    subdirectories.Clear();
                    using var enumerator = new ResilientFileSystemEnumerator(root, nowUtc, options, dir.Path, subdirectories);
                    while (enumerator.MoveNext())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (enumerator.Current is not { } item)
                        {
                            continue;
                        }
                        while (!writer.TryWrite(item))
                        {
                            if (!writer.WaitToWriteAsync(cancellationToken).AsTask().GetAwaiter().GetResult())
                            {
                                return;
                            }
                        }
                    }

                    if (dir.Depth < MaxDepth)
                    {
                        foreach (var sub in subdirectories)
                        {
                            Interlocked.Increment(ref outstanding);
                            queue.Enqueue((sub, dir.Depth + 1));
                            available.Release();
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // One unreadable subdirectory never aborts the scan (Rule 28); an
                    // unreadable ROOT fails the scan like the sequential walker does.
                    if (dir.Depth == 0)
                    {
                        rootFailure = ex;
                    }
                }
                finally
                {
                    if (Interlocked.Decrement(ref outstanding) == 0)
                    {
                        Volatile.Write(ref finished, true);
                        available.Release(workers); // wake everyone to exit
                    }
                }
            }
        }

        try
        {
            var threads = Enumerable.Range(0, workers)
                .Select(_ => Task.Factory.StartNew(Worker, cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default))
                .ToArray();
            Task.WaitAll(threads, cancellationToken);
            if (rootFailure is not null)
            {
                throw rootFailure;
            }
            writer.TryComplete();
        }
        catch (Exception ex) when (ex is OperationCanceledException || (ex is AggregateException agg && agg.InnerExceptions.All(e => e is OperationCanceledException)))
        {
            writer.TryComplete(new OperationCanceledException(cancellationToken));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed while enumerating root {RootId} ({RootPath})", root.Id, root.Path);
            writer.TryComplete(ex);
        }
    }

    public async IAsyncEnumerable<FileIndexEntry> EnumerateRootAsync(
        SearchRoot root,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (string.IsNullOrWhiteSpace(root.Path))
        {
            yield break;
        }

        var channel = Channel.CreateBounded<FileIndexEntry>(new BoundedChannelOptions(8192)
        {
            SingleWriter = !ParallelEnumeration,
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait
        });

        var producerTask = ParallelEnumeration
            ? Task.Factory.StartNew(
                () => ProduceEntriesParallel(root, channel.Writer, cancellationToken),
                cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default)
            : Task.Run(
                () => ProduceEntries(root, channel.Writer, cancellationToken),
                cancellationToken);

        await foreach (var entry in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return entry;
        }

        await producerTask.ConfigureAwait(false);
    }

    private void ProduceEntries(
        SearchRoot root,
        ChannelWriter<FileIndexEntry> writer,
        CancellationToken cancellationToken)
    {
        try
        {
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = true,
                ReturnSpecialDirectories = false,
                // CRITICAL: AttributesToSkip MUST be 0 (None).
                // On Windows Server shares with Data Deduplication / HSM / DFS / custom folder icons,
                // files and directories routinely carry FileAttributes.ReparsePoint, FileAttributes.System,
                // FileAttributes.Offline, or FileAttributes.Hidden. Skipping any of those attributes
                // skips deduplicated files (>32 KB) and entire directory subtrees.
                AttributesToSkip = 0,
                MaxRecursionDepth = 64,
                BufferSize = 65536
            };

            var nowUtc = DateTime.UtcNow;
            using var enumerator = new ResilientFileSystemEnumerator(root, nowUtc, options);

            while (enumerator.MoveNext())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = enumerator.Current;
                if (item is null)
                {
                    continue;
                }

                while (!writer.TryWrite(item))
                {
                    if (!writer.WaitToWriteAsync(cancellationToken).AsTask().GetAwaiter().GetResult())
                    {
                        return;
                    }
                }
            }

            writer.TryComplete();
        }
        catch (OperationCanceledException ex)
        {
            writer.TryComplete(ex);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed while enumerating root {RootId} ({RootPath})", root.Id, root.Path);
            writer.TryComplete(ex);
        }
    }

    /// <summary>
    /// Custom low-level Win32/SMB directory enumerator that never aborts the entire scan when an
    /// individual subdirectory on a network share returns an SMB/reparse/permission error code.
    /// </summary>
    private sealed class ResilientFileSystemEnumerator : FileSystemEnumerator<FileIndexEntry?>
    {
        private readonly SearchRoot _root;
        private readonly DateTime _nowUtc;
        private readonly List<string>? _subdirectorySink;

        public ResilientFileSystemEnumerator(
            SearchRoot root,
            DateTime nowUtc,
            EnumerationOptions options,
            string? directory = null,
            List<string>? subdirectorySink = null)
            : base(directory ?? root.Path, options)
        {
            _root = root;
            _nowUtc = nowUtc;
            _subdirectorySink = subdirectorySink;
        }

        protected override bool ShouldIncludeEntry(ref FileSystemEntry entry)
        {
            var nameSpan = entry.FileName;
            if (nameSpan.IsEmpty)
            {
                return false;
            }

            if (!entry.IsDirectory)
            {
                var fileName = nameSpan.ToString();
                if (ShouldExcludeFileName(fileName) || _root.ShouldExcludeFile(fileName))
                {
                    return false;
                }
            }

            return true;
        }

        protected override bool ShouldRecurseIntoEntry(ref FileSystemEntry entry)
        {
            // Recurse into all subdirectories (including folders marked System due to desktop.ini or DFS links),
            // except system/app-data/cache folders below the location — see SystemFolderRules.
            return entry.IsDirectory && !SystemFolderRules.IsSkippedDirectory(entry.ToFullPath(), _root.Path);
        }

        protected override bool ContinueOnError(int error)
        {
            // Rule 28: One inaccessible, broken-symlink, or timed-out subdirectory on a UNC share
            // must NEVER abort scanning the remaining subdirectories of the root.
            return true;
        }

        protected override FileIndexEntry? TransformEntry(ref FileSystemEntry entry)
        {
            try
            {
                var name = entry.FileName.ToString();
                if (string.IsNullOrEmpty(name))
                {
                    return null;
                }

                var parentPath = entry.Directory.ToString();
                var fullPath = entry.ToFullPath();
                bool isDirectory = entry.IsDirectory;
                var extension = isDirectory ? string.Empty : Path.GetExtension(name);
                if (isDirectory && _subdirectorySink is not null && ShouldRecurseIntoEntry(ref entry))
                {
                    _subdirectorySink.Add(fullPath); // parallel walker queues it
                }

                return new FileIndexEntry
                {
                    RootId = _root.Id,
                    Name = name,
                    FullPath = fullPath,
                    ParentPath = parentPath,
                    IsDirectory = isDirectory,
                    Extension = extension,
                    Size = isDirectory ? null : entry.Length,
                    CreatedUtc = entry.CreationTimeUtc.UtcDateTime,
                    ModifiedUtc = entry.LastWriteTimeUtc.UtcDateTime,
                    LastIndexedUtc = _nowUtc
                };
            }
            catch
            {
                return null;
            }
        }
    }
}
