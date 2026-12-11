namespace Searchlight.Core.Preview;

/// <summary>A rectangle in physical screen pixels.</summary>
public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
}

/// <summary>
/// Where the preview window goes: first open next to the launcher / drawer, later the saved
/// bounds — moved back onto a monitor if the saved spot is no longer visible.
/// </summary>
public static class PreviewPlacement
{
    public const int MinWidth = 480;
    public const int MinHeight = 360;

    /// <summary>Height of the strip at the top of the window that must stay reachable (title bar).</summary>
    private const int TitleStripHeight = 32;
    private const int MinVisibleTitleWidth = 64;
    private const int MinVisibleTitleHeight = 16;

    public static PixelRect Initial(PixelRect launcher, PixelRect workArea, int width = 960, int height = 720)
    {
        var w = Math.Min(Math.Max(width, MinWidth), workArea.Width);
        var h = Math.Min(Math.Max(height, MinHeight), workArea.Height);

        int x;
        int y = launcher.Y;
        if (launcher.Right + w <= workArea.Right)
        {
            x = launcher.Right;
        }
        else if (launcher.X - w >= workArea.X)
        {
            x = launcher.X - w;
        }
        else
        {
            x = workArea.X + (workArea.Width - w) / 2;
            y = workArea.Y + (workArea.Height - h) / 2;
        }

        return Clamp(new PixelRect(x, y, w, h), workArea);
    }

    public static PixelRect Restore(PixelRect saved, IReadOnlyList<PixelRect> workAreas)
    {
        if (workAreas.Count == 0)
        {
            return saved;
        }

        var titleStrip = new PixelRect(saved.X, saved.Y, saved.Width, TitleStripHeight);
        foreach (var area in workAreas)
        {
            var ix = Math.Min(titleStrip.Right, area.Right) - Math.Max(titleStrip.X, area.X);
            var iy = Math.Min(titleStrip.Bottom, area.Bottom) - Math.Max(titleStrip.Y, area.Y);
            if (ix >= MinVisibleTitleWidth && iy >= MinVisibleTitleHeight)
            {
                return saved;
            }
        }

        var target = workAreas[0];
        var w = Math.Min(Math.Max(saved.Width, MinWidth), target.Width);
        var h = Math.Min(Math.Max(saved.Height, MinHeight), target.Height);
        return new PixelRect(target.X + (target.Width - w) / 2, target.Y + (target.Height - h) / 2, w, h);
    }

    private static PixelRect Clamp(PixelRect r, PixelRect area)
    {
        var x = Math.Clamp(r.X, area.X, Math.Max(area.X, area.Right - r.Width));
        var y = Math.Clamp(r.Y, area.Y, Math.Max(area.Y, area.Bottom - r.Height));
        return r with { X = x, Y = y };
    }
}
