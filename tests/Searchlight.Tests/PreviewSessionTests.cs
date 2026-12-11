using Searchlight.Core.Preview;

namespace Searchlight.Tests;

public sealed class PreviewSessionTests
{
    [Fact]
    public void Begin_RevokesPreviousToken()
    {
        var session = new PreviewSession();
        var first = session.Begin(@"\\server\company\a.stl", PreviewKind.Model3D);
        var second = session.Begin(@"\\server\company\b.stl", PreviewKind.Model3D);

        Assert.NotEqual(first.Token, second.Token);
        Assert.Equal(32, second.Token.Length);
        Assert.False(session.TryResolve(first.Token, out _));
        Assert.True(session.TryResolve(second.Token, out var path));
        Assert.Equal(@"\\server\company\b.stl", path);
    }

    [Fact]
    public void TryResolve_UnknownToken_False()
    {
        var session = new PreviewSession();
        session.Begin(@"C:\a.txt", PreviewKind.Text);
        Assert.False(session.TryResolve("0123456789abcdef0123456789abcdef", out _));
        Assert.False(session.TryResolve("", out _));
    }

    [Fact]
    public void IsCurrent_FalseForOlderRequest()
    {
        var session = new PreviewSession();
        var first = session.Begin(@"C:\a.stl", PreviewKind.Model3D);
        var second = session.Begin(@"C:\b.stl", PreviewKind.Model3D);

        Assert.False(session.IsCurrent(first.RequestId));
        Assert.True(session.IsCurrent(second.RequestId));
        Assert.True(second.RequestId > first.RequestId);
    }

    [Fact]
    public void FileUrl_EscapesSpacesHashPercentAndDiacritics()
    {
        var session = new PreviewSession();
        var request = session.Begin(@"\\server\company\PŮDORYS #2 100%.dwg", PreviewKind.Cad2D);

        Assert.StartsWith($"https://file.searchlight/{request.Token}/", request.FileUrl);
        var namePart = request.FileUrl[$"https://file.searchlight/{request.Token}/".Length..];
        Assert.True(namePart.Contains("PU%CC%8A") || namePart.Contains("P%C5%AE"), namePart);
        Assert.Contains("%23", namePart);
        Assert.Contains("%25", namePart);
        Assert.Contains("%20", namePart);
        Assert.DoesNotContain("#", namePart);
        Assert.True(Uri.TryCreate(request.FileUrl, UriKind.Absolute, out var uri));
        Assert.Equal("PŮDORYS #2 100%.dwg", Uri.UnescapeDataString(uri!.Segments[^1]));
    }

    [Fact]
    public void LoadMessage_SerializesCamelCase()
    {
        var message = new PreviewLoadMessage("load", 7, PreviewMessages.KindName(PreviewKind.Cad2D),
            "https://file.searchlight/abc/x.dwg", "x.dwg", ".dwg", 1234, "dark",
            new Dictionary<string, string> { ["Fit"] = "Přizpůsobit" });

        var json = PreviewMessages.ToJson(message);

        Assert.Contains("\"type\":\"load\"", json);
        Assert.Contains("\"kind\":\"cad2d\"", json);
        Assert.Contains("\"requestId\":7", json);
        Assert.Contains("\"theme\":\"dark\"", json);
        Assert.Contains("\"strings\":{\"Fit\":", json);
    }

    [Fact]
    public void KindName_IsLowerCase() => Assert.Equal("model3d", PreviewMessages.KindName(PreviewKind.Model3D));

    [Fact]
    public void Parse_ErrorEvent()
    {
        var ev = PreviewMessages.Parse("{\"type\":\"error\",\"requestId\":3,\"message\":\"bad file\"}");
        Assert.NotNull(ev);
        Assert.Equal("error", ev!.Type);
        Assert.Equal(3, ev.RequestId);
        Assert.Equal("bad file", ev.Message);
        Assert.Null(ev.Percent);
    }

    [Fact]
    public void Parse_ProgressEvent()
    {
        var ev = PreviewMessages.Parse("{\"type\":\"progress\",\"requestId\":4,\"percent\":42}");
        Assert.Equal(42, ev!.Percent);
    }

    [Fact]
    public void Parse_PerfEvent_CarriesStageAndElapsedMs()
    {
        var ev = PreviewMessages.Parse("{\"type\":\"perf\",\"requestId\":5,\"message\":\"parsed\",\"ms\":1234}");
        Assert.Equal("perf", ev!.Type);
        Assert.Equal("parsed", ev.Message);
        Assert.Equal(1234, ev.Ms);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("{\"requestId\":1}")]
    [InlineData("\"just a string\"")]
    public void Parse_Garbage_ReturnsNull(string json) => Assert.Null(PreviewMessages.Parse(json));
}
