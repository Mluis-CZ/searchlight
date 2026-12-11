using Searchlight.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Searchlight.App;

/// <summary>
/// Attached property that colours a TextBlock or FontIcon with the theme-aware icon brush for a
/// semantic <see cref="UiTone"/>. Looks the brush up in App.xaml's theme dictionaries for the
/// element's own ActualTheme (the window can differ from the system theme) and re-applies it
/// when that theme changes, so status colours stay readable on both dark and light surfaces.
/// </summary>
public static class ThemeTint
{
    public static readonly DependencyProperty ToneProperty = DependencyProperty.RegisterAttached(
        "Tone", typeof(string), typeof(ThemeTint), new PropertyMetadata(null, OnToneChanged));

    public static string GetTone(DependencyObject element) => (string)element.GetValue(ToneProperty);

    public static void SetTone(DependencyObject element, string value) => element.SetValue(ToneProperty, value);

    private static readonly DependencyProperty IsHookedProperty = DependencyProperty.RegisterAttached(
        "IsHooked", typeof(bool), typeof(ThemeTint), new PropertyMetadata(false));

    private static void OnToneChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element) return;

        if (!(bool)element.GetValue(IsHookedProperty))
        {
            element.SetValue(IsHookedProperty, true);
            element.ActualThemeChanged += (s, _) => Apply((FrameworkElement)s);
        }

        Apply(element);
    }

    internal static string BrushKeyFor(string? tone) => tone switch
    {
        UiTone.Success => "IconGreenBrush",
        UiTone.Caution => "IconAmberBrush",
        UiTone.Critical => "IconRedBrush",
        UiTone.Neutral => "IconGrayBrush",
        _ => "IconBlueBrush"
    };

    private static void Apply(FrameworkElement element)
    {
        var brush = Resolve(BrushKeyFor(GetTone(element)), element.ActualTheme);
        if (brush is null) return;

        switch (element)
        {
            case TextBlock text: text.Foreground = brush; break;
            case IconElement icon: icon.Foreground = brush; break;
            case Control control: control.Foreground = brush; break;
        }
    }

    private static Brush? Resolve(string key, ElementTheme theme)
    {
        var resources = Application.Current?.Resources;
        if (resources is null) return null;

        // High contrast always wins: the HighContrast dictionary maps every icon brush to system text.
        var hc = new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
        var dictionaryKey = hc ? "HighContrast" : theme == ElementTheme.Light ? "Light" : "Default";

        if (resources.ThemeDictionaries.TryGetValue(dictionaryKey, out var dict)
            && dict is ResourceDictionary themed
            && themed.TryGetValue(key, out var value))
        {
            return value as Brush;
        }

        return resources.TryGetValue(key, out var fallback) ? fallback as Brush : null;
    }
}
