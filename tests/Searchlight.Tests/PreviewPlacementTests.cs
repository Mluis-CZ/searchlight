using Searchlight.Core.Models;
using Searchlight.Core.Preview;
using Searchlight.Core.Services;

namespace Searchlight.Tests;

public sealed class PreviewPlacementTests
{
    private static bool Inside(PixelRect r, PixelRect area) =>
        r.X >= area.X && r.Y >= area.Y && r.X + r.Width <= area.X + area.Width && r.Y + r.Height <= area.Y + area.Height;

    [Fact]
    public void Initial_PlacesRightOfLauncherWhenRoom()
    {
        var work = new PixelRect(0, 0, 2560, 1400);
        var r = PreviewPlacement.Initial(new PixelRect(100, 100, 800, 600), work);
        Assert.Equal(900, r.X);
        Assert.Equal(960, r.Width);
        Assert.Equal(720, r.Height);
        Assert.True(Inside(r, work));
    }

    [Fact]
    public void Initial_PlacesLeftOfDrawer()
    {
        var work = new PixelRect(0, 0, 2560, 1400);
        var r = PreviewPlacement.Initial(new PixelRect(2100, 0, 460, 1400), work);
        Assert.True(r.X + r.Width <= 2100);
        Assert.True(Inside(r, work));
    }

    [Fact]
    public void Initial_CentersWhenNoRoom()
    {
        var work = new PixelRect(0, 0, 1280, 720);
        var r = PreviewPlacement.Initial(new PixelRect(240, 60, 800, 600), work);
        Assert.True(Inside(r, work));
        Assert.True(r.Width >= 480);
        Assert.True(r.Height >= 360);
    }

    [Fact]
    public void Initial_ShrinksToSmallWorkArea()
    {
        var work = new PixelRect(0, 0, 800, 500);
        var r = PreviewPlacement.Initial(new PixelRect(100, 50, 600, 400), work);
        Assert.True(Inside(r, work));
        Assert.Equal(800, r.Width);
        Assert.Equal(500, r.Height);
    }

    [Fact]
    public void Restore_KeepsVisibleBounds()
    {
        var saved = new PixelRect(1950, 100, 1000, 700);
        var areas = new[] { new PixelRect(0, 0, 1920, 1040), new PixelRect(1920, 0, 2560, 1400) };
        Assert.Equal(saved, PreviewPlacement.Restore(saved, areas));
    }

    [Fact]
    public void Restore_MovesOffscreenWindowOntoMonitor()
    {
        var work = new PixelRect(0, 0, 1920, 1040);
        var r = PreviewPlacement.Restore(new PixelRect(5000, 200, 1000, 700), [work]);
        Assert.True(Inside(r, work));
        Assert.Equal(1000, r.Width);
        Assert.Equal(700, r.Height);
    }

    [Fact]
    public void Restore_TitleBarAboveScreen_IsMoved()
    {
        var work = new PixelRect(0, 0, 1920, 1040);
        var r = PreviewPlacement.Restore(new PixelRect(100, -500, 1000, 700), [work]);
        Assert.True(Inside(r, work));
    }

    [Fact]
    public void Settings_RoundTripPreviewFields()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sl-settings-{Guid.NewGuid():N}.json");
        try
        {
            var service = new UserSettingsService(path);
            service.Load();
            Assert.Null(service.Current.PreviewWindowBounds);
            Assert.False(service.Current.PreviewFollowSelection);

            service.Current.PreviewWindowBounds = new PixelRect(10, 20, 1000, 700);
            service.Current.PreviewFollowSelection = true;
            service.Save();

            var reloaded = new UserSettingsService(path);
            reloaded.Load();
            Assert.Equal(new PixelRect(10, 20, 1000, 700), reloaded.Current.PreviewWindowBounds);
            Assert.True(reloaded.Current.PreviewFollowSelection);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
