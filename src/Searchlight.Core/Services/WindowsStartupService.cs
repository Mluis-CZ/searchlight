using Microsoft.Win32;

namespace Searchlight.Core.Services;

/// <summary>
/// Manages optional Windows startup registration in HKCU\Software\Microsoft\Windows\CurrentVersion\Run.
/// </summary>
public sealed class WindowsStartupService
{
    public const string RunRegistryKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string AppRegistryValueName = "Searchlight";
    public const string BackgroundStartupArg = "--background";

    private readonly string _executablePath;

    public WindowsStartupService(string? executablePath = null)
    {
        _executablePath = executablePath ?? Environment.ProcessPath ?? string.Empty;
    }

    public bool IsStartupEnabled()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKeyPath, writable: false);
            var val = key?.GetValue(AppRegistryValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public void SetStartupEnabled(bool enabled)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKeyPath, writable: true);
            if (key is null)
            {
                return;
            }

            if (enabled)
            {
                var command = BuildStartupCommandValue(_executablePath);
                if (!string.IsNullOrWhiteSpace(command))
                {
                    key.SetValue(AppRegistryValueName, command, RegistryValueKind.String);
                }
            }
            else
            {
                key.DeleteValue(AppRegistryValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
        }
    }

    public static string BuildStartupCommandValue(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return string.Empty;
        }

        return $"\"{executablePath.Trim('\"')}\" {BackgroundStartupArg}";
    }
}
