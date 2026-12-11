using System.Net;
using System.Text.RegularExpressions;
using Searchlight.Core.Localization;

namespace Searchlight.Tests;

/// <summary>
/// Guards the Czech dictionary without flipping the global language (other test classes
/// run in parallel and assert English text).
/// </summary>
public sealed partial class LocalizationTests
{
    [GeneratedRegex(@"\{(\d+)(:[^}]*)?\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"\b(?:Text|Content|Header|PlaceholderText|ToolTipService\.ToolTip|OnContent|OffContent|Title)=""([^""{]*)""")]
    private static partial Regex XamlLiteral();

    [Fact]
    public void EveryTranslation_KeepsTheSamePlaceholders()
    {
        foreach (var (en, cs) in CzechStrings.Map)
        {
            var expected = Placeholder().Matches(en).Select(m => m.Value).Order();
            var actual = Placeholder().Matches(cs).Select(m => m.Value).Order();
            Assert.True(expected.SequenceEqual(actual), $"Placeholder mismatch: \"{en}\" → \"{cs}\"");
        }
    }

    [Fact]
    public void EveryVisibleXamlString_HasACzechTranslation()
    {
        var appDir = Path.Combine(FindRepoRoot(), "src", "Searchlight.App");
        var xamlFiles = Directory.GetFiles(appDir, "*.xaml", SearchOption.TopDirectoryOnly);
        Assert.Contains(xamlFiles, f => f.EndsWith("MainWindow.xaml", StringComparison.OrdinalIgnoreCase));
        var missing = xamlFiles
            .SelectMany(path => XamlLiteral().Matches(File.ReadAllText(path)))
            .Select(m => WebUtility.HtmlDecode(m.Groups[1].Value))
            .Where(IsUserFacingText)
            .Distinct()
            .Where(text => !CzechStrings.Map.ContainsKey(text))
            .ToList();

        Assert.True(missing.Count == 0, "Missing Czech strings:\n" + string.Join("\n", missing));
    }

    [Fact]
    public void FallsBackToEnglish_ForUnknownText() => Assert.Equal("Searchlight", Loc.T("Searchlight"));

    /// <summary>Skips app names, key caps, file-extension lists and pure symbols.</summary>
    private static bool IsUserFacingText(string text) =>
        text.Any(char.IsLetter) &&
        !text.StartsWith('.') &&
        !text.StartsWith("e.g.", StringComparison.Ordinal) &&
        !text.StartsWith("+ .", StringComparison.Ordinal) &&
        !text.StartsWith("+ _", StringComparison.Ordinal) &&
        text is not ("Searchlight" or "Ctrl" or "Esc" or "B" or "Čeština"
            or "Alt" or "Shift" or "Tab" or "Space" or "P" or "C"
            or "Ctrl+↵" or "Alt+P" or "Ctrl+D" or "D") && // key caps
        !text.StartsWith("ext:", StringComparison.Ordinal) && // query syntax examples
        !text.StartsWith("in:", StringComparison.Ordinal) &&
        !text.StartsWith("size:", StringComparison.Ordinal) &&
        !text.StartsWith("modified:", StringComparison.Ordinal) &&
        !text.StartsWith("text:", StringComparison.Ordinal) &&
        !text.StartsWith("changed:", StringComparison.Ordinal) &&
        !text.StartsWith("dupes:", StringComparison.Ordinal) &&
        !text.StartsWith("pump ext:", StringComparison.Ordinal) &&
        !text.Contains("SQLite FTS5 index across enabled UNC roots", StringComparison.Ordinal); // automation help text

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Searchlight.sln")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new DirectoryNotFoundException("Searchlight.sln not found");
    }
}
