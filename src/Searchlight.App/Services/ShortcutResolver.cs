using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace Searchlight.App.Services;

/// <summary>
/// Where a .lnk points (Windows' Recent folder is full of them). Reads only the shortcut file:
/// no Resolve() call, so a target on a share or an unplugged drive is never contacted.
/// </summary>
internal static class ShortcutResolver
{
    public static string? TryGetTarget(string lnkPath)
    {
        object? link = null;
        try
        {
            link = new ShellLink();
            ((IPersistFile)link).Load(lnkPath, 0); // STGM_READ
            var buffer = new StringBuilder(1024);
            ((IShellLinkW)link).GetPath(buffer, buffer.Capacity, 0, SLGP_RAWPATH);
            var target = Environment.ExpandEnvironmentVariables(buffer.ToString());
            return string.IsNullOrWhiteSpace(target) ? null : target;
        }
        catch (Exception)
        {
            return null; // damaged shortcut or one to a non-file item (a control panel page, an app)
        }
        finally
        {
            if (link is not null)
            {
                Marshal.ReleaseComObject(link);
            }
        }
    }

    private const uint SLGP_RAWPATH = 0x4;

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink
    {
    }

    /// <summary>Only the first slot is declared: GetPath is all we call.</summary>
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, nint pfd, uint fFlags);
    }
}
