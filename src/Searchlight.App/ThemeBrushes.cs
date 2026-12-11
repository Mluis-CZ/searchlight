using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI.ViewManagement;

namespace Searchlight.App;

/// <summary>
/// Fluent brushes for code-behind that follow the WINDOW's theme. Application.Current.Resources
/// resolves theme resources for the app/system theme, so with Windows in dark mode and Searchlight
/// set to Light, a looked-up TextFillColorSecondaryBrush came back near-white on a white panel.
/// Light/Dark values are the WinUI 3 Fluent tokens; in high contrast the system brushes are used.
/// </summary>
internal static class ThemeBrushes
{
    private static readonly AccessibilitySettings Accessibility = new();
    private static readonly UISettings Ui = new();

    public static Brush TextSecondary(FrameworkElement scope) =>
        Pick(scope, "TextFillColorSecondaryBrush", light: 0x9E000000, dark: 0xC5FFFFFF);

    public static Brush SubtleSecondary(FrameworkElement scope) =>
        Pick(scope, "SubtleFillColorSecondaryBrush", light: 0x09000000, dark: 0x0FFFFFFF);

    public static Brush SubtleTertiary(FrameworkElement scope) =>
        Pick(scope, "SubtleFillColorTertiaryBrush", light: 0x06000000, dark: 0x0AFFFFFF);

    /// <summary>AccentTextFillColorPrimary: accent dark 2 on light, accent light 3 on dark.</summary>
    public static Brush AccentText(FrameworkElement scope)
    {
        if (Accessibility.HighContrast)
        {
            return (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"];
        }
        return new SolidColorBrush(Ui.GetColorValue(IsLight(scope) ? UIColorType.AccentDark2 : UIColorType.AccentLight3));
    }

    private static Brush Pick(FrameworkElement scope, string key, uint light, uint dark)
    {
        if (Accessibility.HighContrast)
        {
            return (Brush)Application.Current.Resources[key];
        }
        var argb = IsLight(scope) ? light : dark;
        return new SolidColorBrush(Windows.UI.Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
    }

    private static bool IsLight(FrameworkElement scope) => scope.ActualTheme == ElementTheme.Light;
}
