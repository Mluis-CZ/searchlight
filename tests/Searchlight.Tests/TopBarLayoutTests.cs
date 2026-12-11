using System.Xml.Linq;
using Searchlight.Core.Models;

namespace Searchlight.Tests;

public sealed class TopBarLayoutTests
{
    [Fact]
    public void HeaderButton_CyclesThroughAllThreeLayouts()
    {
        Assert.Equal(PresentationMode.RightDrawer, PresentationModes.Next(PresentationMode.Windows11Launcher));
        Assert.Equal(PresentationMode.TopBar, PresentationModes.Next(PresentationMode.RightDrawer));
        Assert.Equal(PresentationMode.Windows11Launcher, PresentationModes.Next(PresentationMode.TopBar));
    }

    [Fact]
    public void LayoutComboBox_ItemsFollowTheEnumOrder_AndTopBarHasItsOwnAnimations()
    {
        XNamespace ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir!.FullName, "Searchlight.sln")))
        {
            dir = dir.Parent;
        }
        var doc = XDocument.Load(Path.Combine(dir.FullName, "src", "Searchlight.App", "MainWindow.xaml"));

        var combo = doc.Descendants(ui + "ComboBox").Single(e => (string?)e.Attribute(x + "Name") == "LayoutComboBox");
        // ApplyPresentationLayout selects index (int)mode
        Assert.Equal(["Launcher", "Drawer", "TopBar"], combo.Elements(ui + "ComboBoxItem").Select(i => (string?)i.Attribute("Tag")));

        var names = doc.Descendants(ui + "Storyboard").Select(s => (string?)s.Attribute(x + "Name")).ToList();
        Assert.Contains("TopBarEntranceStoryboard", names);
        Assert.Contains("TopBarExitStoryboard", names);
    }
}
