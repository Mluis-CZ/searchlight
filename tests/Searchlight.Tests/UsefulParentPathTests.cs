using Searchlight.Core.Models;

namespace Searchlight.Tests;

public sealed class UsefulParentPathTests
{
    [Theory]
    [InlineData(@"C:\Users\alex\AppData\Local\Programs\Something\resources\app\icons\files", @"C:\…\icons\files")]
    [InlineData(@"\\server\company\SALES\CAD\PUBLIC\DRAWINGS\2024\Customer Projects\Long name", @"\\server\…\Customer Projects\Long name")]
    [InlineData(@"E:\Documents", @"E:\Documents")]
    [InlineData(@"\\server\company\PHOTOS", @"\\server\company\PHOTOS")]
    public void KeepsTheRealRoot(string parent, string expected)
        => Assert.Equal(expected, SearchResult.FormatUsefulParentPath(parent));
}
