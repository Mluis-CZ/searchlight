using System.Diagnostics;
using System.Runtime.InteropServices;
using Searchlight.Core.Models;

namespace Searchlight.Core.Services;

/// <summary>
/// Preserves real UNC paths and uses Windows shell associations without requiring mapped drives.
/// Folder: explorer.exe "<UNC path>"
/// File:   opens with Windows default associated application (or reveals in Explorer via /select,"<UNC path>").
/// </summary>
public sealed class ExplorerService : IExplorerService
{
    private const uint SEE_MASK_INVOKEIDLIST = 0x0000000C;
    private const int SW_SHOW = 5;

    public bool OpenResult(SearchResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (string.IsNullOrWhiteSpace(result.FullPath))
        {
            return false;
        }

        return result.IsDirectory
            ? RevealInExplorer(result)
            : OpenWithDefaultAssociation(result);
    }

    public bool RevealInExplorer(SearchResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var path = result.FullPath;
        if (string.IsNullOrWhiteSpace(path) ||
            (result.IsDirectory ? !Directory.Exists(path) : !File.Exists(path)))
        {
            return false;
        }

        try
        {
            var arguments = BuildExplorerArguments(path, result.IsDirectory);
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = arguments,
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool OpenWithDefaultAssociation(SearchResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var path = result.FullPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (result.IsDirectory)
        {
            return RevealInExplorer(result);
        }

        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool ShowProperties(SearchResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (string.IsNullOrWhiteSpace(result.FullPath) ||
            (result.IsDirectory ? !Directory.Exists(result.FullPath) : !File.Exists(result.FullPath)))
        {
            return false;
        }

        var info = new SHELLEXECUTEINFOW
        {
            cbSize = Marshal.SizeOf<SHELLEXECUTEINFOW>(),
            fMask = SEE_MASK_INVOKEIDLIST,
            lpVerb = "properties",
            lpFile = result.FullPath,
            nShow = SW_SHOW
        };

        return ShellExecuteExW(ref info);
    }

    public static string BuildExplorerArguments(string uncPath, bool isDirectory)
    {
        return isDirectory
            ? $"\"{uncPath}\""
            : $"/select,\"{uncPath}\"";
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHELLEXECUTEINFOW
    {
        public int cbSize;
        public uint fMask;
        public nint hwnd;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpVerb;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpFile;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpParameters;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpDirectory;
        public int nShow;
        public nint hInstApp;
        public nint lpIDList;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpClass;
        public nint hkeyClass;
        public uint dwHotKey;
        public nint hIconOrMonitor;
        public nint hProcess;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ShellExecuteExW(ref SHELLEXECUTEINFOW lpExecInfo);
}
