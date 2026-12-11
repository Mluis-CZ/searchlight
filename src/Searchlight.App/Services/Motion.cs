using Windows.UI.ViewManagement;

namespace Searchlight.App.Services;

/// <summary>
/// Honours Windows Settings → Accessibility → Visual effects → "Animation effects".
/// When it is off, the launcher shows and hides instantly and content does not fade.
/// </summary>
internal static class Motion
{
    private static readonly UISettings Settings = new();

    public static bool Enabled
    {
        get
        {
            try
            {
                return Settings.AnimationsEnabled;
            }
            catch
            {
                return true;
            }
        }
    }
}
