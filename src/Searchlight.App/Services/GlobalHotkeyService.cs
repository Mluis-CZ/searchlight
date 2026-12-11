using System.Runtime.InteropServices;
using Searchlight.Core.Services;

namespace Searchlight.App.Services;

/// <summary>
/// Registers global shortcut Ctrl + Space via Win32 RegisterHotKey and hooks WM_HOTKEY on the launcher HWND.
/// </summary>
public sealed class GlobalHotkeyService : IGlobalHotkeyService
{
    private const int HotkeyId = 0xBF10;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_NOREPEAT = 0x4000;
    private const uint VK_SPACE = 0x20;
    private const uint WM_HOTKEY = 0x0312;

    private delegate nint SubclassProc(nint hWnd, uint uMsg, nint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData);

    private nint _windowHandle;
    private bool _registered;
    private SubclassProc? _subclassDelegate;

    public event EventHandler? HotkeyPressed;

    public bool Register(nint windowHandle)
    {
        if (_registered)
        {
            return true;
        }

        _windowHandle = windowHandle;
        _subclassDelegate = WindowSubclassProc;
        SetWindowSubclass(_windowHandle, _subclassDelegate, 1, 0);

        _registered = RegisterHotKey(_windowHandle, HotkeyId, MOD_CONTROL | MOD_NOREPEAT, VK_SPACE);
        return _registered;
    }

    /// <summary>
    /// Re-registers the global hotkey with a different modifier/key combination.
    /// Returns false when the combination is already taken by another application.
    /// </summary>
    public bool UpdateHotkey(uint modifiers, uint virtualKey)
    {
        if (_windowHandle == 0)
        {
            return false;
        }

        if (_registered)
        {
            UnregisterHotKey(_windowHandle, HotkeyId);
            _registered = false;
        }

        _registered = RegisterHotKey(_windowHandle, HotkeyId, modifiers | MOD_NOREPEAT, virtualKey);
        return _registered;
    }

    public void Unregister()
    {
        if (_registered && _windowHandle != 0)
        {
            UnregisterHotKey(_windowHandle, HotkeyId);
            _registered = false;
        }

        if (_windowHandle != 0 && _subclassDelegate is not null)
        {
            RemoveWindowSubclass(_windowHandle, _subclassDelegate, 1);
            _subclassDelegate = null;
        }
    }

    private nint WindowSubclassProc(nint hWnd, uint uMsg, nint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData)
    {
        if (uMsg == WM_HOTKEY && (int)wParam == HotkeyId)
        {
            HotkeyPressed?.Invoke(this, EventArgs.Empty);
            return 0;
        }

        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    public void Dispose()
    {
        Unregister();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(nint hWnd, int id);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(nint hWnd, SubclassProc pfnSubclass, nuint uIdSubclass, nuint dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool RemoveWindowSubclass(nint hWnd, SubclassProc pfnSubclass, nuint uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint hWnd, uint uMsg, nint wParam, nint lParam);
}
