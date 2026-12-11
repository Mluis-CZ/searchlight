using Searchlight.Core.Preview;

namespace Searchlight.Tests;

public sealed class PrefetchReadStreamTests
{
    private static byte[] Data(int n) => Enumerable.Range(0, n).Select(i => (byte)(i * 7)).ToArray();

    private sealed class ThreadRecordingStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public HashSet<int> ReadThreads { get; } = [];
        public override int Read(byte[] buffer, int offset, int count)
        {
            lock (ReadThreads) ReadThreads.Add(Environment.CurrentManagedThreadId);
            return base.Read(buffer, offset, count);
        }
        public bool Disposed { get; private set; }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
    }

    [Fact]
    public void ReturnsTheSameBytes_InSmallReads()
    {
        var data = Data(3_000_000);
        using var s = new PrefetchReadStream(new MemoryStream(data), blockSize: 64 * 1024, maxBlocks: 4);
        var copy = new MemoryStream();
        var buffer = new byte[10_000];
        int n;
        while ((n = s.Read(buffer, 0, buffer.Length)) > 0)
        {
            copy.Write(buffer, 0, n);
        }
        Assert.Equal(data, copy.ToArray());
        Assert.Equal(data.Length, s.Position);
    }

    [Fact]
    public void DiskReadsHappenOffTheCallingThread()
    {
        var inner = new ThreadRecordingStream(Data(500_000));
        using var s = new PrefetchReadStream(inner, blockSize: 32 * 1024, maxBlocks: 2);
        s.CopyTo(Stream.Null);
        Assert.DoesNotContain(Environment.CurrentManagedThreadId, inner.ReadThreads);
    }

    [Fact]
    public void SeekRestartsAtTheNewPosition()
    {
        var data = Data(200_000);
        using var s = new PrefetchReadStream(new MemoryStream(data), blockSize: 16 * 1024, maxBlocks: 2);
        var first = new byte[100];
        s.ReadExactly(first);
        s.Position = 150_000;
        var rest = new byte[100];
        s.ReadExactly(rest);
        Assert.Equal(data.AsSpan(150_000, 100).ToArray(), rest);
        Assert.Equal(200_000, s.Length);
    }

    [Fact]
    public void Dispose_StopsAndClosesTheFile()
    {
        var inner = new ThreadRecordingStream(Data(5_000_000));
        var s = new PrefetchReadStream(inner, blockSize: 64 * 1024, maxBlocks: 2);
        s.ReadExactly(new byte[10]);
        s.Dispose();
        Assert.True(SpinWait.SpinUntil(() => inner.Disposed, 2000));
    }

    [Fact]
    public void StopsReadingAhead_OnceNoLongerWanted_EvenWithoutFurtherReads()
    {
        // WebView2 may drop a response without reading on or disposing it: the read-ahead must not
        // sit on a full queue (thread, memory, file) for ever.
        var inner = new ThreadRecordingStream(Data(64 * 4096));
        var wanted = true;
        var stream = new PrefetchReadStream(inner, blockSize: 4096, maxBlocks: 2, keepReading: () => wanted);
        stream.ReadExactly(new byte[10]); // starts the worker; it fills the queue and waits
        Thread.Sleep(200);
        wanted = false;
        Thread.Sleep(1500);
        var stoppedAt = inner.Position;
        Thread.Sleep(600);
        Assert.Equal(stoppedAt, inner.Position);
        Assert.True(inner.Position < inner.Length);
        // The body then just ends early (no hang waiting for blocks that never come).
        var rest = 0;
        for (int n; (n = stream.Read(new byte[4096])) > 0;) rest += n;
        Assert.True(10 + rest < inner.Length);
    }
}
