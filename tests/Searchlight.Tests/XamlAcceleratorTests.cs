using System.Xml.Linq;

namespace Searchlight.Tests;

/// <summary>
/// WinUI shows a tooltip with the key name (Czech: "Zruš" for Esc) wherever the mouse rests over an
/// element that owns keyboard accelerators, unless the element hides it. Window-wide shortcuts
/// (Esc, F11) must never show that tooltip.
/// </summary>
public class XamlAcceleratorTests
{
    [Fact]
    public void ElementsWithKeyboardAccelerators_HideTheAcceleratorTooltip()
    {
        var appDir = Path.Combine(FindRepoRoot(), "src", "Searchlight.App");
        var offenders = new List<string>();
        foreach (var path in Directory.GetFiles(appDir, "*.xaml", SearchOption.TopDirectoryOnly))
        {
            var doc = XDocument.Load(path);
            foreach (var list in doc.Descendants().Where(e => e.Name.LocalName.EndsWith(".KeyboardAccelerators", StringComparison.Ordinal)))
            {
                var owner = list.Parent!;
                if ((string?)owner.Attribute("KeyboardAcceleratorPlacementMode") != "Hidden")
                {
                    offenders.Add($"{Path.GetFileName(path)}: {owner.Name.LocalName} {(string?)owner.Attribute(XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml"))}");
                }
            }
        }
        Assert.Empty(offenders);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Searchlight.sln")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found");
    }
}
