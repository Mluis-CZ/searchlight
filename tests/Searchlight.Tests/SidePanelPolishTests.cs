using System.Xml.Linq;
using Searchlight.Core.Models;

namespace Searchlight.Tests;

/// <summary>
/// 0.1.20 side-panel polish: the pre-draw surface colour, the pin setting, semantic status tones,
/// the "no instant hover tooltips in settings" rule (help text lives on ⓘ buttons instead), and the
/// bundled Fluent colour icons.
/// </summary>
public class SidePanelPolishTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void WindowSurface_MatchesComposedLauncherTones()
    {
        Assert.Equal(((byte)0x25, (byte)0x25, (byte)0x25), WindowSurface.Background(isDark: true));
        Assert.Equal(((byte)0xE8, (byte)0xE8, (byte)0xE8), WindowSurface.Background(isDark: false));
    }

    [Fact]
    public void WindowSurface_ToColorRef_IsBgrOrder()
    {
        Assert.Equal(0x00332211u, WindowSurface.ToColorRef(((byte)0x11, (byte)0x22, (byte)0x33)));
    }

    [Fact]
    public void KeepPanelOpen_DefaultsToOff()
    {
        Assert.False(new UserSettings().KeepPanelOpen);
    }

    [Theory]
    [InlineData(SearchRootStatus.Ready, UiTone.Success)]
    [InlineData(SearchRootStatus.Scanning, UiTone.Info)]
    [InlineData(SearchRootStatus.Syncing, UiTone.Info)]
    [InlineData(SearchRootStatus.Unavailable, UiTone.Caution)]
    [InlineData(SearchRootStatus.Error, UiTone.Critical)]
    [InlineData(SearchRootStatus.Pending, UiTone.Neutral)]
    public void RootStatus_MapsToSemanticTone(SearchRootStatus status, string tone)
    {
        Assert.Equal(tone, new SearchRoot { Status = status }.StatusTone);
    }

    [Theory]
    [InlineData("✓ Saved", UiTone.Success)]
    [InlineData("⚠ Path not reachable", UiTone.Caution)]
    [InlineData("✕ Failed", UiTone.Critical)]
    [InlineData("⟳ Syncing", UiTone.Info)]
    [InlineData("", UiTone.Info)]
    [InlineData(null, UiTone.Info)]
    public void FeedbackMessage_MapsToSemanticTone(string? message, string tone)
    {
        Assert.Equal(tone, UiTone.FromStatusMessage(message));
    }

    [Fact]
    public void SettingsPanel_HasNoHoverTooltipsOnComboBoxItems()
    {
        var panel = LoadMainWindow().Descendants().Single(e => (string?)e.Attribute(X + "Name") == "CompanionSidePanelBody");
        var offenders = panel.Descendants()
            .Where(e => e.Name.LocalName == "ComboBoxItem"
                && (e.Attribute("ToolTipService.ToolTip") is not null || e.Elements().Any(c => c.Name.LocalName == "ToolTipService.ToolTip")))
            .Select(e => (string?)e.Attribute("Content") ?? e.Name.LocalName)
            .ToList();
        Assert.Empty(offenders);
    }

    [Fact]
    public void SettingsPanel_InfoButtonsCarryHelpText()
    {
        var infoButtons = LoadMainWindow().Descendants()
            .Where(e => e.Name.LocalName == "Button" && ((string?)e.Attribute("Style"))?.Contains("InfoButtonStyle", StringComparison.Ordinal) == true)
            .ToList();

        Assert.NotEmpty(infoButtons);
        Assert.All(infoButtons, b => Assert.False(string.IsNullOrWhiteSpace((string?)b.Attribute("ToolTipService.ToolTip"))));
    }

    [Fact]
    public void AddLocation_UsesADialogWithItsOwnErrorBar()
    {
        var doc = LoadMainWindow();
        var dialog = doc.Descendants().Single(e => (string?)e.Attribute(X + "Name") == "RootEditorDialog");
        Assert.Equal("ContentDialog", dialog.Name.LocalName);
        Assert.Contains(dialog.Descendants(), e => (string?)e.Attribute(X + "Name") == "RootEditorErrorBar");
        Assert.DoesNotContain(doc.Descendants(), e => (string?)e.Attribute(X + "Name") == "RootEditorCard");
    }

    [Fact]
    public void FluentColorIcons_ReferencedFromXaml_AreBundledWithTheirLicense()
    {
        const string prefix = "ms-appx:///Assets/FluentColor/";
        var appDir = Path.Combine(RepoRoot(), "src", "Searchlight.App");
        var sources = LoadMainWindow().Descendants()
            .Select(e => (string?)e.Attribute("Source"))
            .Where(s => s is not null && s.StartsWith(prefix, StringComparison.Ordinal))
            .Select(s => s!.Substring(prefix.Length))
            .Distinct()
            .ToList();

        Assert.NotEmpty(sources);
        foreach (var file in sources)
        {
            Assert.True(File.Exists(Path.Combine(appDir, "Assets", "FluentColor", file)), $"Missing {file}");
        }
        Assert.True(File.Exists(Path.Combine(appDir, "Assets", "FluentColor", "LICENSE.txt")));
        Assert.Contains(@"Assets\FluentColor\**", File.ReadAllText(Path.Combine(appDir, "Searchlight.App.csproj")));
    }

    [Fact]
    public void QuickStart_IsOneSlimRowOfPickers_NotChipRows()
    {
        XNamespace ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var panel = LoadMainWindow().Descendants()
            .Single(e => (string?)e.Attribute(X + "Name") == "QuickStartPanel");

        Assert.Empty(panel.Descendants(ui + "Expander"));
        Assert.Empty(panel.Descendants(ui + "ToggleButton"));
        Assert.Equal(["QuickLocationButton", "QuickTypeButton", "QuickBrowseButton"],
            panel.Descendants(ui + "DropDownButton").Select(b => (string?)b.Attribute(X + "Name")));
        // Browse items put a view keyword the query parser knows into the box
        var browseTags = panel.Descendants(ui + "MenuFlyoutItem").Select(i => (string?)i.Attribute("Tag")).ToList();
        Assert.Equal(["changed:", "dupes:"], browseTags);
        Assert.All(browseTags, tag => Assert.NotEqual(SearchView.Normal, Searchlight.Core.Search.SearchQuery.Parse(tag).View));

        var typeChecks = panel.Descendants(ui + "CheckBox").Select(c => (string?)c.Attribute("Tag")).ToList();
        Assert.Equal(new[] { "Pdf", "CadDrawings", "ThreeDModels", "Photos", "Office", "FoldersOnly" }, typeChecks);
        Assert.All(typeChecks, tag => Assert.True(Enum.TryParse<SearchFileTypeFilter>(tag, out _)));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Searchlight.sln")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found");
    }

    private static XDocument LoadMainWindow() =>
        XDocument.Load(Path.Combine(RepoRoot(), "src", "Searchlight.App", "MainWindow.xaml"));
}
