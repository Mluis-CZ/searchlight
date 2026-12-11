using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Searchlight.App.Services;

/// <summary>
/// Real Windows toast notifications for this unpackaged app: they land in the notification
/// list (Win+N) and are held there silently during Do Not Disturb — unlike legacy tray
/// balloons, which Windows drops. Works without package identity by registering an AppUserModelID
/// under HKCU\Software\Classes\AppUserModelId (display name + icon), the same mechanism the
/// Windows Community Toolkit uses for desktop apps. Avoids the Windows App SDK AppNotification
/// API, which depends on the Singleton MSIX that self-contained installs can't rely on.
/// </summary>
public static class ToastNotifier
{
    public const string AppUserModelId = "Searchlight.Desktop";

    private static bool _registered;

    /// <summary>Raised on the toast's thread when the user clicks a notification.</summary>
    public static event EventHandler? Activated;

    /// <summary>Registers the AUMID for this process. Call once at startup, before any window is shown.</summary>
    public static void Register()
    {
        try
        {
            using (var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{AppUserModelId}"))
            {
                key.SetValue("DisplayName", "Searchlight");
                var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "Searchlight.ico");
                if (File.Exists(icon))
                {
                    key.SetValue("IconUri", icon);
                }
            }
            SetCurrentProcessExplicitAppUserModelID(AppUserModelId);
            _registered = true;
        }
        catch (Exception ex)
        {
            App.Log.Write(Microsoft.Extensions.Logging.LogLevel.Warning, "Toast", "AUMID registration failed; using tray notifications", ex);
        }
    }

    /// <summary>Shows a toast; returns false when Windows refused it (caller falls back to the tray balloon).</summary>
    public static bool TryShow(string title, string message, string tag)
    {
        if (!_registered)
        {
            return false;
        }

        try
        {
            var xml = new XmlDocument();
            xml.LoadXml($"""
                <toast launch="action=update">
                  <visual>
                    <binding template="ToastGeneric">
                      <text>{SecurityElement.Escape(title)}</text>
                      <text>{SecurityElement.Escape(message)}</text>
                    </binding>
                  </visual>
                </toast>
                """);
            var toast = new ToastNotification(xml) { Tag = tag, Group = "updates" };
            toast.Activated += (_, _) => Activated?.Invoke(null, EventArgs.Empty);
            var notifier = ToastNotificationManager.CreateToastNotifier(AppUserModelId);
            if (notifier.Setting != NotificationSetting.Enabled)
            {
                // Notifications disabled for the app (or by policy) — Show would be silently dropped
                App.Log.Write(Microsoft.Extensions.Logging.LogLevel.Warning, "Toast", $"Notifications not enabled: {notifier.Setting}");
                return false;
            }
            notifier.Show(toast);
            return true;
        }
        catch (Exception ex)
        {
            App.Log.Write(Microsoft.Extensions.Logging.LogLevel.Warning, "Toast", "Toast failed; using tray notification", ex);
            return false;
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SetCurrentProcessExplicitAppUserModelID(string appId);
}
