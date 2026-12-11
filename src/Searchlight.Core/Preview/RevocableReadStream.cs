namespace Searchlight.Core.Preview;

/// <summary>
/// The body of a preview file response. WebView2 keeps reading a response to the end even after
/// the page has given it up, so a superseded 400 MB STEP kept the disk (or share) and the file
/// server busy and the next preview's file waited behind it. Once <c>isCurrent</c> says the
/// preview was replaced, reads return end-of-stream and the file is closed.
/// </summary>
public sealed class RevocableReadStream(Stream inner, Func<bool> isCurrent) : Stream
{
    private bool _revoked;

    public override bool CanRead => true;
    public override bool CanSeek => inner.CanSeek && !_revoked;
    public override bool CanWrite => false;
    public override long Length => inner.Length;

    public override long Position
    {
        get => _revoked ? 0 : inner.Position;
        set => inner.Position = value;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (!StillCurrent())
        {
            return 0;
        }
        return inner.Read(buffer);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (!StillCurrent())
        {
            return 0;
        }
        return await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    private bool StillCurrent()
    {
        if (_revoked)
        {
            return false;
        }
        if (isCurrent())
        {
            return true;
        }
        _revoked = true;
        inner.Dispose(); // release the file at once
        return false;
    }

    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }
        base.Dispose(disposing);
    }
}
