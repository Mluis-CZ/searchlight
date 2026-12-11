using System.Globalization;

namespace Searchlight.Core.Localization;

/// <summary>
/// Minimal string localization keyed by the English text itself: untranslated strings
/// simply fall back to English, so a missing entry can never break the UI.
/// Language is chosen once at startup ("System" follows the Windows display language).
/// </summary>
public static class Loc
{
    public const string System = "System";
    public const string English = "en";
    public const string Czech = "cs";

    public static string Language { get; private set; } = English;

    public static bool IsCzech => Language == Czech;

    /// <summary>setting: "System", "en" or "cs".</summary>
    public static void SetLanguage(string? setting)
    {
        Language = setting switch
        {
            English => English,
            Czech => Czech,
            _ => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == Czech ? Czech : English
        };
    }

    public static string T(string english) =>
        IsCzech && CzechStrings.Map.TryGetValue(english, out var cs) ? cs : english;

    public static bool TryTranslate(string english, out string translated)
    {
        if (IsCzech && CzechStrings.Map.TryGetValue(english, out var cs))
        {
            translated = cs;
            return true;
        }
        translated = english;
        return false;
    }

    /// <summary>Translates a composite format ("{0} results") then formats it.</summary>
    public static string F(string englishFormat, params object?[] args) =>
        string.Format(CultureInfo.CurrentCulture, T(englishFormat), args);
}
