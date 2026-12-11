namespace Searchlight.Core.Services;

/// <summary>
/// Folders whose CONTENTS are never indexed: operating-system and program folders at a drive root,
/// app data and tool caches in a user profile, build/VCS folders anywhere, and Searchlight's own data
/// folder (a whole-drive location would otherwise index its own database and feed on its own writes).
/// The folder entry itself stays searchable. Rules apply only BELOW a location: a location that is
/// itself one of these folders (e.g. C:\Program Files) is indexed normally.
/// </summary>
public static class SystemFolderRules
{
    /// <summary>Skipped wherever they appear (safe on file shares too).</summary>
    private static readonly HashSet<string> AnywhereNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".git", ".svn", ".hg", "__pycache__", "$Recycle.Bin", "System Volume Information"
    };

    /// <summary>Directly under a local drive root (C:\Windows, ...).</summary>
    private static readonly HashSet<string> DriveRootNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "Program Files", "Program Files (x86)", "ProgramData", "$WinREAgent", "$SysReset",
        "$Windows.~BT", "$Windows.~WS", "Windows.old", "Recovery", "PerfLogs", "MSOCache", "Config.Msi", "OneDriveTemp"
    };

    /// <summary>Directly under a user profile (C:\Users\name\...): app data and developer tool caches.</summary>
    private static readonly HashSet<string> ProfileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "AppData", ".nuget", ".cache", ".vscode", ".windsurf", ".cursor", ".bun", ".cargo", ".rustup",
        ".gradle", ".m2", ".npm", ".pnpm-store", ".android", ".dotnet", ".conda", ".pub-cache", ".gem"
    };

    /// <summary>Profiles that are not a person's: links to ProgramData and the new-user template.</summary>
    private static readonly HashSet<string> SystemProfileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "All Users", "Default", "Default User"
    };

    private static readonly string AppDataFolder = TrimEnd(Path.GetDirectoryName(LocalDatabaseConfig.GetDefaultDatabasePath()) ?? string.Empty);

    /// <summary>True when the contents of <paramref name="directoryPath"/> must not be indexed.</summary>
    public static bool IsSkippedDirectory(string directoryPath, string rootPath)
    {
        var dir = TrimEnd(directoryPath);
        var root = TrimEnd(rootPath);
        if (dir.Length <= root.Length)
        {
            return false; // the location itself (or above it) is always indexed
        }

        if (AppDataFolder.Length > 0 && string.Equals(dir, AppDataFolder, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var name = Path.GetFileName(dir);
        if (AnywhereNames.Contains(name))
        {
            return true;
        }

        // Local paths only: "X:\name" or "X:\Users\profile\name"
        if (dir.Length < 4 || dir[1] != ':' || dir[2] != '\\')
        {
            return false;
        }

        if (DriveRootNames.Contains(name))
        {
            return dir.AsSpan(3).IndexOf('\\') < 0; // X:\name
        }
        if (ProfileNames.Contains(name))
        {
            var rest = dir.AsSpan(3); // Users\profile\name
            return rest.StartsWith(@"Users\", StringComparison.OrdinalIgnoreCase) && rest.Count('\\') == 2;
        }
        if (SystemProfileNames.Contains(name))
        {
            var rest = dir.AsSpan(3); // Users\All Users (a link to ProgramData)
            return rest.StartsWith(@"Users\", StringComparison.OrdinalIgnoreCase) && rest.Count('\\') == 1;
        }
        return false;
    }

    /// <summary>True when <paramref name="fullPath"/> lies inside a skipped folder below <paramref name="rootPath"/>.</summary>
    public static bool IsInsideSkippedFolder(string fullPath, string rootPath)
    {
        var root = TrimEnd(rootPath);
        var parent = Path.GetDirectoryName(TrimEnd(fullPath));
        while (!string.IsNullOrEmpty(parent) && parent.Length > root.Length)
        {
            if (IsSkippedDirectory(parent, root))
            {
                return true;
            }
            parent = Path.GetDirectoryName(parent);
        }
        return false;
    }

    private static string TrimEnd(string path) =>
        path.Length > 3 ? path.TrimEnd('\\', '/') : path;
}
