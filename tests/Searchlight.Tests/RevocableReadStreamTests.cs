using Searchlight.Core.Preview;

namespace Searchlight.Tests;

public sealed class RevocableReadStreamTests
{
    private sealed class TrackingStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public bool Disposed { get; private set; }
        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    [Fact]
    public void ReadsThrough_WhileCurrent()
    {
        var data = Enumerable.Range(0, 1000).Select(i => (byte)i).ToArray();
        using var s = new RevocableReadStream(new MemoryStream(data), () => true);
        var copy = new MemoryStream();
        s.CopyTo(copy);
        Assert.Equal(data, copy.ToArray());
        Assert.Equal(1000, s.Length);
    }

    [Fact]
    public void EndsAndReleasesTheFile_OnceRevoked()
    {
        var current = true;
        var inner = new TrackingStream(new byte[100_000]);
        using var s = new RevocableReadStream(inner, () => current);
        var buffer = new byte[4096];
        Assert.Equal(4096, s.Read(buffer, 0, buffer.Length));

        current = false; // a newer preview started: stop feeding the old response
        Assert.Equal(0, s.Read(buffer, 0, buffer.Length));
        Assert.Equal(0, s.Read(buffer.AsSpan()));
        Assert.True(inner.Disposed);
    }

    [Fact]
    public void Session_TokenCurrentUntilNextBeginOrRevoke()
    {
        var session = new PreviewSession();
        var first = session.Begin(@"C:\a.step", PreviewKind.Model3D);
        Assert.True(session.IsTokenCurrent(first.Token));
        var second = session.Begin(@"C:\b.dwg", PreviewKind.Cad2D);
        Assert.False(session.IsTokenCurrent(first.Token));
        Assert.True(session.IsTokenCurrent(second.Token));
        session.Revoke();
        Assert.False(session.IsTokenCurrent(second.Token));
    }
}
