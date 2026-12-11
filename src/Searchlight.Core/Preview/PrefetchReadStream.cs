using System.Collections.Concurrent;

namespace Searchlight.Core.Preview;

/// <summary>
/// Reads a file ahead on a worker thread in blocks, so the caller's reads are memory copies.
/// WebView2 pulls a custom response body on the UI thread: serving a 400 MB STEP straight from a
/// FileStream kept the UI thread in disk reads (search results and the next preview waited).
/// Seeking restarts the read-ahead at the new position.
/// </summary>
public sealed class PrefetchReadStream : Stream
{
    private readonly Stream _inner;
    private readonly int _blockSize;
    private readonly int _maxBlocks;
    private readonly Func<bool>? _keepReading;
    private readonly object _gate = new();
    private BlockingCollection<byte[]>? _blocks;
    private CancellationTokenSource? _cts;
    private Task? _worker;
    private byte[]? _current;
    private int _currentOffset;
    private long _position;
    private bool _disposed;

    /// <param name="keepReading">Polled while the queue is full: false stops the read-ahead even if the
    /// reader never reads on or disposes the stream (the body then ends early).</param>
    public PrefetchReadStream(Stream inner, int blockSize = 1024 * 1024, int maxBlocks = 8, Func<bool>? keepReading = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        _blockSize = Math.Max(4096, blockSize);
        _maxBlocks = Math.Max(1, maxBlocks);
        _keepReading = keepReading;
        _position = inner.CanSeek ? inner.Position : 0;
    }

    public override bool CanRead => !_disposed;
    public override bool CanSeek => _inner.CanSeek && !_disposed;
    public override bool CanWrite => false;
    public override long Length => _inner.Length;

    public override long Position
    {
        get => _position;
        set => Seek(value, SeekOrigin.Begin);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (buffer.Length == 0)
        {
            return 0;
        }
        if (_current is null || _currentOffset >= _current.Length)
        {
            var blocks = EnsureStarted();
            if (!blocks.TryTake(out _current, Timeout.Infinite))
            {
                _current = null;
                return 0; // end of file (or stopped)
            }
            _currentOffset = 0;
        }
        var n = Math.Min(buffer.Length, _current.Length - _currentOffset);
        _current.AsSpan(_currentOffset, n).CopyTo(buffer);
        _currentOffset += n;
        _position += n;
        return n;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            _ => Length + offset,
        };
        if (target == _position)
        {
            return _position;
        }
        StopWorker();
        _inner.Position = target;
        _position = target;
        _current = null;
        return _position;
    }

    private BlockingCollection<byte[]> EnsureStarted()
    {
        lock (_gate)
        {
            if (_blocks is not null)
            {
                return _blocks;
            }
            var blocks = new BlockingCollection<byte[]>(_maxBlocks);
            var cts = new CancellationTokenSource();
            _blocks = blocks;
            _cts = cts;
            _worker = Task.Run(() => Fill(blocks, cts.Token));
            return blocks;
        }
    }

    private void Fill(BlockingCollection<byte[]> blocks, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var buffer = new byte[_blockSize];
                var filled = 0;
                while (filled < buffer.Length)
                {
                    var n = _inner.Read(buffer, filled, buffer.Length - filled);
                    if (n == 0)
                    {
                        break;
                    }
                    filled += n;
                }
                if (filled == 0)
                {
                    break;
                }
                var block = filled == buffer.Length ? buffer : buffer[..filled];
                while (!blocks.TryAdd(block, 500, ct))
                {
                    if (_keepReading?.Invoke() == false)
                    {
                        while (blocks.TryTake(out _)) { } // free the read-ahead now
                        return;
                    }
                }
                if (filled < buffer.Length)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            // read error: the reader sees end of stream (the response is cut short)
        }
        finally
        {
            blocks.CompleteAdding();
        }
    }

    private void StopWorker()
    {
        Task? worker;
        lock (_gate)
        {
            _cts?.Cancel();
            worker = _worker;
            _blocks = null;
            _cts = null;
            _worker = null;
        }
        try
        {
            worker?.Wait(TimeSpan.FromSeconds(5)); // the inner stream must be idle before it moves
        }
        catch (AggregateException)
        {
        }
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            Task? worker;
            lock (_gate)
            {
                _cts?.Cancel();
                worker = _worker;
            }
            // Close the file once the worker has let go of it (without blocking the caller).
            if (worker is null)
            {
                _inner.Dispose();
            }
            else
            {
                _ = worker.ContinueWith(_ => _inner.Dispose(), TaskScheduler.Default);
            }
        }
        base.Dispose(disposing);
    }
}
