using System.Diagnostics;
using Searchlight.Core.Preview;

namespace Searchlight.Tests;

public sealed class PreviewFileAccessTests
{
    [Theory]
    [InlineData("bytes=0-99", 1000, 0, 99)]
    [InlineData("bytes=500-", 1000, 500, 999)]
    [InlineData("bytes=-100", 1000, 900, 999)]
    [InlineData("bytes=0-5000", 1000, 0, 999)]
    [InlineData("BYTES=10-20", 1000, 10, 20)]
    public void HttpRange_ParsesSatisfiableRanges(string header, long length, long start, long end)
    {
        Assert.True(HttpRange.TryParse(header, length, out var range));
        Assert.Equal(start, range.Start);
        Assert.Equal(end, range.End);
        Assert.Equal(end - start + 1, range.Length);
    }

    [Theory]
    [InlineData("bytes=1000-", 1000)]
    [InlineData("bytes=50-10", 1000)]
    [InlineData("bytes=0-10,20-30", 1000)]
    [InlineData("items=0-10", 1000)]
    [InlineData("bytes=abc", 1000)]
    [InlineData("bytes=0-0", 0)]
    public void HttpRange_RejectsUnsatisfiableOrUnsupported(string header, long length) =>
        Assert.False(HttpRange.TryParse(header, length, out _));

    [Theory]
    [InlineData(".STL", "model/stl")]
    [InlineData(".png", "image/png")]
    [InlineData(".pdf", "application/pdf")]
    [InlineData(".mp4", "video/mp4")]
    [InlineData(".log", "text/plain")]
    [InlineData(".whatever", "application/octet-stream")]
    [InlineData(null, "application/octet-stream")]
    public void ContentTypes_ByExtension(string? ext, string expected) =>
        Assert.Equal(expected, PreviewContentTypes.For(ext));

    [Fact]
    public void SubStream_ExposesOnlyTheWindow()
    {
        var inner = new MemoryStream(Enumerable.Range(0, 100).Select(i => (byte)i).ToArray());
        using var sub = new SubStream(inner, 10, 5);

        Assert.Equal(5, sub.Length);
        var buffer = new byte[20];
        Assert.Equal(5, sub.Read(buffer, 0, 20));
        Assert.Equal(new byte[] { 10, 11, 12, 13, 14 }, buffer[..5]);
        Assert.Equal(0, sub.Read(buffer, 0, 20));

        sub.Seek(2, SeekOrigin.Begin);
        Assert.Equal(12, sub.ReadByte());
        sub.Position = 4;
        Assert.Equal(14, sub.ReadByte());
        Assert.Equal(-1, sub.ReadByte());
    }

    [Fact]
    public async Task OpenWithTimeout_ThrowsTimeoutQuickly_WhenOpenHangs()
    {
        // Review focus 1: an unreachable share must fail within the timeout, not hang the window.
        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAsync<TimeoutException>(() => PreviewFileAccess.OpenWithTimeoutAsync(
            () => { Thread.Sleep(3000); return new MemoryStream(); }, TimeSpan.FromMilliseconds(150), CancellationToken.None));
        Assert.True(sw.ElapsedMilliseconds < 2000, $"took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task OpenWithTimeout_HonoursCancellation()
    {
        using var cts = new CancellationTokenSource(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PreviewFileAccess.OpenWithTimeoutAsync(
            () => { Thread.Sleep(3000); return new MemoryStream(); }, TimeSpan.FromSeconds(30), cts.Token));
    }

    [Fact]
    public async Task OpenWithTimeout_ReturnsStream()
    {
        await using var stream = await PreviewFileAccess.OpenWithTimeoutAsync(
            () => new MemoryStream([1, 2, 3]), TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Equal(3, stream.Length);
    }

    [Fact]
    public async Task CopyWithStallTimeout_CopiesUpToMaxBytesWithProgress()
    {
        var source = new MemoryStream(new byte[300_000]);
        var dest = new MemoryStream();
        var reports = new List<long>();
        var copied = await PreviewFileAccess.CopyWithStallTimeoutAsync(
            source, dest, maxBytes: 200_000, TimeSpan.FromSeconds(5), new SyncProgress(reports.Add), CancellationToken.None);

        Assert.Equal(200_000, copied);
        Assert.Equal(200_000, dest.Length);
        Assert.NotEmpty(reports);
        Assert.Equal(200_000, reports[^1]);
    }

    [Fact]
    public async Task CopyWithStallTimeout_ThrowsTimeout_WhenReadStalls()
    {
        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAsync<TimeoutException>(() => PreviewFileAccess.CopyWithStallTimeoutAsync(
            new StallingStream(), new MemoryStream(), null, TimeSpan.FromMilliseconds(150), null, CancellationToken.None));
        Assert.True(sw.ElapsedMilliseconds < 2000, $"took {sw.ElapsedMilliseconds} ms");
    }

    private sealed class SyncProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }

    /// <summary>A read that never completes unless cancelled — like a dead SMB connection.</summary>
    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) { Thread.Sleep(Timeout.Infinite); return 0; }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
