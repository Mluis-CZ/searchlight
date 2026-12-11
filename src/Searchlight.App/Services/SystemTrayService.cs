using System.Runtime.InteropServices;
using Searchlight.Core.Localization;

namespace Searchlight.App.Services;

/// <summary>
/// Manages the single-instance Windows system tray notification icon via Shell_NotifyIconW.
/// Supports left-click to open the Launcher and right-click context menu (Open Launcher, Locations Settings, Exit).
/// </summary>
public sealed class SystemTrayService : IDisposable
{
    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_INFO = 0x00000010;
    private const uint NIIF_USER = 0x00000004;        // use our own icon in the notification
    private const uint NIIF_LARGE_ICON = 0x00000020;
    private const uint NIN_BALLOONUSERCLICK = WM_USER + 5;

    private const uint WM_USER = 0x0400;
    private const uint WM_TRAYICON = WM_USER + 0xBF1;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_CONTEXTMENU = 0x007B;

    private const uint MF_STRING = 0x00000000;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint TPM_RETURNCMD = 0x0100;
    private const uint TPM_NONOTIFY = 0x0080;
    private const uint TPM_BOTTOMALIGN = 0x0020;

    private const int IDI_APPLICATION = 32512;

    private const int CMD_OPEN_LAUNCHER = 1001;
    private const int CMD_OPEN_LOCATIONS = 1002;
    private const int CMD_EXIT_APP = 1003;
    private const int CMD_INSTALL_UPDATE = 1004;

    private delegate nint SubclassProc(nint hWnd, uint uMsg, nint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData);

    private nint _windowHandle;
    private bool _added;
    private SubclassProc? _subclassDelegate;

    private string? _updateVersion;

    public event EventHandler? OpenLauncherRequested;
    public event EventHandler? OpenLocationsRequested;
    public event EventHandler? ExitRequested;
    /// <summary>The user clicked the update notification or "Install update" in the tray menu.</summary>
    public event EventHandler? UpdateRequested;

    /// <summary>
    /// Marks the tray icon (tooltip + menu item) and, when <paramref name="notify"/> is set, shows a
    /// Windows notification. Uses the tray icon's own notification (NIF_INFO), which Windows 10/11
    /// render as a regular toast — no COM activator or package identity needed.
    /// </summary>
    /// <returns>Whether Windows accepted the tray update (false = tray icon missing or call failed).</returns>
    public bool ShowUpdateAvailable(string version, string title, string message, bool notify)
    {
        _updateVersion = version;
        if (!_added)
        {
            return false;
        }

        var data = CreateNotifyIconData(_windowHandle, updateBadge: true);
        data.szTip = $"Searchlight — {title} ({version})";
        if (notify)
        {
            data.uFlags |= NIF_INFO;
            data.szInfoTitle = title;
            data.szInfo = message;
            data.dwInfoFlags = NIIF_USER | NIIF_LARGE_ICON;
            data.hBalloonIcon = LoadLargeIcon();
        }
        return Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    public void Initialize(nint windowHandle)
    {
        if (_added || windowHandle == 0)
        {
            return;
        }

        _windowHandle = windowHandle;
        _subclassDelegate = TraySubclassProc;
        SetWindowSubclass(_windowHandle, _subclassDelegate, 2, 0);

        var data = CreateNotifyIconData(_windowHandle);
        _added = Shell_NotifyIconW(NIM_ADD, ref data);
    }

    /// <summary>Removes the update marker (user skipped this version).</summary>
    public void ClearUpdateAvailable()
    {
        _updateVersion = null;
        if (_added)
        {
            var data = CreateNotifyIconData(_windowHandle);
            Shell_NotifyIconW(NIM_MODIFY, ref data);
        }
    }

    private nint TraySubclassProc(nint hWnd, uint uMsg, nint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData)
    {
        if (uMsg == WM_TRAYICON)
        {
            uint mouseMsg = (uint)(lParam.ToInt64() & 0xFFFF);
            if (mouseMsg == NIN_BALLOONUSERCLICK && _updateVersion is not null)
            {
                UpdateRequested?.Invoke(this, EventArgs.Empty);
                return 0;
            }

            if (mouseMsg == WM_LBUTTONUP)
            {
                OpenLauncherRequested?.Invoke(this, EventArgs.Empty);
                return 0;
            }

            if (mouseMsg == WM_RBUTTONUP || mouseMsg == WM_CONTEXTMENU)
            {
                ShowContextMenu(hWnd);
                return 0;
            }
        }

        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    private void ShowContextMenu(nint hWnd)
    {
        nint hMenu = CreatePopupMenu();
        if (hMenu == 0)
        {
            return;
        }

        try
        {
            if (_updateVersion is not null)
            {
                AppendMenuW(hMenu, MF_STRING, CMD_INSTALL_UPDATE, $"{Loc.T("Install update")} {_updateVersion}…");
                AppendMenuW(hMenu, MF_SEPARATOR, 0, null);
            }
            AppendMenuW(hMenu, MF_STRING, CMD_OPEN_LAUNCHER, "Open Searchlight (Ctrl + Space)");
            AppendMenuW(hMenu, MF_STRING, CMD_OPEN_LOCATIONS, "Search Locations & Settings");
            AppendMenuW(hMenu, MF_SEPARATOR, 0, null);
            AppendMenuW(hMenu, MF_STRING, CMD_EXIT_APP, "Exit Searchlight");

            GetCursorPos(out var pt);
            SetForegroundWindow(hWnd);

            int cmd = TrackPopupMenuEx(
                hMenu,
                TPM_RETURNCMD | TPM_NONOTIFY | TPM_BOTTOMALIGN,
                pt.X,
                pt.Y,
                hWnd,
                0);

            switch (cmd)
            {
                case CMD_OPEN_LAUNCHER:
                    OpenLauncherRequested?.Invoke(this, EventArgs.Empty);
                    break;
                case CMD_OPEN_LOCATIONS:
                    OpenLocationsRequested?.Invoke(this, EventArgs.Empty);
                    break;
                case CMD_EXIT_APP:
                    ExitRequested?.Invoke(this, EventArgs.Empty);
                    break;
                case CMD_INSTALL_UPDATE:
                    UpdateRequested?.Invoke(this, EventArgs.Empty);
                    break;
            }
        }
        finally
        {
            DestroyMenu(hMenu);
        }
    }

    private static nint LoadLargeIcon()
    {
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Searchlight.ico");
        return File.Exists(iconPath) ? LoadImageW(0, iconPath, 1, 64, 64, 0x00000010) : 0;
    }

    /// <param name="updateBadge">Use the icon with the orange "update waiting" dot.</param>
    private static NOTIFYICONDATAW CreateNotifyIconData(nint hWnd, bool updateBadge = false)
    {
        nint customIcon = 0;
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", updateBadge ? "Searchlight-update.ico" : "Searchlight.ico");
        if (!File.Exists(iconPath))
        {
            iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Searchlight.ico");
        }
        if (File.Exists(iconPath))
        {
            // System small-icon size: 16 px at 100%, 20/24 px at 125/150% — avoids a blurry upscale
            var size = GetSystemMetrics(SM_CXSMICON);
            customIcon = LoadImageW(0, iconPath, 1, size, size, 0x00000010);
        }

        var data = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = hWnd,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_TRAYICON,
            hIcon = customIcon != 0 ? customIcon : LoadIconW(0, (nint)IDI_APPLICATION),
            szTip = "Searchlight (Ctrl + Space)"
        };
        return data;
    }

    public void Dispose()
    {
        if (_added && _windowHandle != 0)
        {
            var data = CreateNotifyIconData(_windowHandle);
            Shell_NotifyIconW(NIM_DELETE, ref data);
            _added = false;
        }

        if (_windowHandle != 0 && _subclassDelegate is not null)
        {
            RemoveWindowSubclass(_windowHandle, _subclassDelegate, 2);
            _subclassDelegate = null;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        // Extended fields (Vista+) — required for NIF_INFO notifications
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint LoadIconW(nint hInstance, nint lpIconName);

    private const int SM_CXSMICON = 49;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint LoadImageW(nint hInst, string lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

    [DllImport("user32.dll")]
    private static extern nint CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(nint hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenuEx(nint hMenu, uint uFlags, int x, int y, nint hWnd, nint lptpm);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(nint hMenu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(nint hWnd, SubclassProc pfnSubclass, nuint uIdSubclass, nuint dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool RemoveWindowSubclass(nint hWnd, SubclassProc pfnSubclass, nuint uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint hWnd, uint uMsg, nint wParam, nint lParam);
}
