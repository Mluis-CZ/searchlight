namespace Searchlight.Core.Models;

public enum PresentationMode
{
    Windows11Launcher = 0,
    RightDrawer = 1,
    /// <summary>Docked at the top edge of the screen, sliding down; the search box is focused.</summary>
    TopBar = 2
}

public static class PresentationModes
{
    /// <summary>The layout the header button switches to: Launcher → Drawer → Top bar → Launcher.</summary>
    public static PresentationMode Next(PresentationMode mode) => mode switch
    {
        PresentationMode.Windows11Launcher => PresentationMode.RightDrawer,
        PresentationMode.RightDrawer => PresentationMode.TopBar,
        _ => PresentationMode.Windows11Launcher
    };
}

public sealed record SearchScopeOption(long? RootId, string DisplayName)
{
    public bool IsAllEnabledLocations => RootId is null;
    public override string ToString() => DisplayName;
}
