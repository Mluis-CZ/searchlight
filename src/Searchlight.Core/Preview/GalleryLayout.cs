namespace Searchlight.Core.Preview;

/// <summary>Gallery tile size from the space available, so tiles fill the row in every layout.</summary>
public static class GalleryLayout
{
    public const double TargetWidth = 190;
    public const double MinWidth = 140;
    public const double Gap = 6;
    public const double TextHeight = 58;

    /// <summary>
    /// About 190 px per tile: 5 per row in the launcher, 3–4 in the drawer or with side panels open.
    /// ItemWidth includes the 6 px gap; the picture is a little wider than tall.
    /// </summary>
    public static (int Columns, double ItemWidth, double ItemHeight) TileSize(double width)
    {
        var usable = Math.Max(MinWidth, width - 2); // a hair spare so rounding never wraps a tile
        var columns = Math.Max(1, (int)Math.Round(usable / TargetWidth));
        while (columns > 1 && usable / columns - Gap < MinWidth)
        {
            columns--;
        }
        var itemWidth = Math.Floor(usable / columns);
        var pictureHeight = Math.Round((itemWidth - Gap) * 0.78);
        return (columns, itemWidth, pictureHeight + TextHeight + Gap);
    }
}
