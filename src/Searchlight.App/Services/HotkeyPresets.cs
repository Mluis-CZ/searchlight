namespace Searchlight.App.Services;

/// <summary>
/// Selectable global hotkey combinations shown in Settings.
/// Win32 modifier/virtual-key codes (MOD_ALT, MOD_CONTROL, MOD_SHIFT).
/// </summary>
public sealed record HotkeyPreset(string DisplayName, uint Modifiers, uint VirtualKey)
{
    public override string ToString() => DisplayName;
}

public static class HotkeyPresets
{
    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;
    public const uint ModShift = 0x0004;
    public const uint VkSpace = 0x20;
    public const uint VkF = 0x46;

    public const string DefaultDisplayName = "Ctrl + Space";

    public static readonly IReadOnlyList<HotkeyPreset> All =
    [
        new(DefaultDisplayName, ModControl, VkSpace),
        new("Ctrl + Alt + Space", ModControl | ModAlt, VkSpace),
        new("Alt + Space", ModAlt, VkSpace),
        new("Ctrl + Shift + F", ModControl | ModShift, VkF)
    ];

    public static HotkeyPreset FromDisplayName(string? displayName)
    {
        return All.FirstOrDefault(p =>
            string.Equals(p.DisplayName, displayName, StringComparison.OrdinalIgnoreCase)) ?? All[0];
    }
}
