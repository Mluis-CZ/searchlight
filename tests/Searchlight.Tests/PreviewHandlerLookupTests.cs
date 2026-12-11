using Searchlight.Core.Preview;

namespace Searchlight.Tests;

public class PreviewHandlerLookupTests
{
    private const string Word = "{84F66100-FF7C-4fb4-B0C0-02CD7FB668FE}";
    private const string InprocOnly = "{11111111-1111-1111-1111-111111111111}";
    private const string Surrogated = "{22222222-2222-2222-2222-222222222222}";
    private const string PrevhostAppId = "{6d2b5079-2f0b-48dd-ab7f-97cec514d30b}";

    private sealed class FakeRegistry : IClassesRootReader
    {
        public readonly Dictionary<string, Dictionary<string, string>> Keys = new(StringComparer.OrdinalIgnoreCase);

        public FakeRegistry Set(string key, string? name, string value)
        {
            if (!Keys.TryGetValue(key, out var values))
            {
                Keys[key] = values = new(StringComparer.OrdinalIgnoreCase);
            }
            values[name ?? string.Empty] = value;
            return this;
        }

        public bool KeyExists(string key) => Keys.ContainsKey(key);

        public string? GetValue(string key, string? name = null) =>
            Keys.TryGetValue(key, out var values) && values.TryGetValue(name ?? string.Empty, out var v) ? v : null;
    }

    private static FakeRegistry Registry() => new FakeRegistry()
        .Set(@"CLSID\" + Word + @"\LocalServer32", null, @"C:\Office\WINWORD.EXE")
        .Set(@"CLSID\" + InprocOnly + @"\InprocServer32", null, @"C:\x\handler.dll")
        .Set(@"CLSID\" + Surrogated + @"\InprocServer32", null, @"C:\x\handler2.dll")
        .Set(@"CLSID\" + Surrogated, "AppID", PrevhostAppId)
        .Set(@"AppID\" + PrevhostAppId, "DllSurrogate", @"%SystemRoot%\system32\prevhost.exe");

    [Fact]
    public void FindsAHandlerRegisteredOnTheExtension()
    {
        var reg = Registry().Set(@".docx\shellex\" + PreviewHandlerLookup.PreviewHandlerShellEx, null, Word);
        Assert.Equal(Guid.Parse(Word), PreviewHandlerLookup.Find(".docx", reg));
    }

    [Fact]
    public void FindsAHandlerRegisteredOnTheProgId()
    {
        var reg = Registry()
            .Set(".doc", null, "Word.Document.8")
            .Set(@"Word.Document.8\shellex\" + PreviewHandlerLookup.PreviewHandlerShellEx, null, Word);
        Assert.Equal(Guid.Parse(Word), PreviewHandlerLookup.Find("doc", reg));
    }

    [Fact]
    public void FindsAHandlerUnderSystemFileAssociations()
    {
        var reg = Registry().Set(@"SystemFileAssociations\.rtf\shellex\" + PreviewHandlerLookup.PreviewHandlerShellEx, null, Word);
        Assert.Equal(Guid.Parse(Word), PreviewHandlerLookup.Find(".rtf", reg));
    }

    [Fact]
    public void InProcessOnlyHandlers_AreNeverUsed()
    {
        var reg = Registry().Set(@".abc\shellex\" + PreviewHandlerLookup.PreviewHandlerShellEx, null, InprocOnly);
        Assert.Null(PreviewHandlerLookup.Find(".abc", reg));
    }

    [Fact]
    public void HandlersRunInASurrogateProcess_AreUsed()
    {
        var reg = Registry().Set(@".abc\shellex\" + PreviewHandlerLookup.PreviewHandlerShellEx, null, Surrogated);
        Assert.Equal(Guid.Parse(Surrogated), PreviewHandlerLookup.Find(".abc", reg));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(".none")]
    public void NoHandler_ReturnsNull(string? ext)
    {
        Assert.Null(PreviewHandlerLookup.Find(ext, Registry()));
    }

    [Fact]
    public void GarbageClsid_ReturnsNull()
    {
        var reg = Registry().Set(@".abc\shellex\" + PreviewHandlerLookup.PreviewHandlerShellEx, null, "not a guid");
        Assert.Null(PreviewHandlerLookup.Find(".abc", reg));
    }
}
