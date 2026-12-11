namespace Searchlight.Core.Models;

/// <summary>
/// Semantic colour tones for status text and glyphs. The app resolves each tone to a
/// theme-aware brush so the same status reads well on dark and light surfaces.
/// </summary>
public static class UiTone
{
    public const string Success = "Success";
    public const string Info = "Info";
    public const string Caution = "Caution";
    public const string Critical = "Critical";
    public const string Neutral = "Neutral";

    /// <summary>Tone for a feedback message that starts with a status symbol (✓ ⚠ ✕ ⟳).</summary>
    public static string FromStatusMessage(string? message)
    {
        if (string.IsNullOrEmpty(message)) return Info;
        return message[0] switch
        {
            '⚠' => Caution,
            '✕' => Critical,
            '✓' => Success,
            _ => Info
        };
    }
}
