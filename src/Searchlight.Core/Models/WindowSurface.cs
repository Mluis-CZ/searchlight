namespace Searchlight.Core.Models;

/// <summary>
/// Solid colours that stand in for the acrylic surface wherever Windows shows the window
/// before XAML has drawn it (a freshly exposed strip while the window grows, the first
/// frame after show). Matching the composed panel tone hides the gap instead of flashing
/// black or white. Values are sampled from the composed launcher surface.
/// </summary>
public static class WindowSurface
{
    public static (byte R, byte G, byte B) Background(bool isDark) =>
        isDark ? ((byte)0x25, (byte)0x25, (byte)0x25) : ((byte)0xE8, (byte)0xE8, (byte)0xE8);

    /// <summary>Win32 COLORREF (0x00BBGGRR) for CreateSolidBrush.</summary>
    public static uint ToColorRef((byte R, byte G, byte B) color) =>
        (uint)(color.R | (color.G << 8) | (color.B << 16));
}
