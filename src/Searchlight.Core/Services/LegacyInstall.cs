namespace Searchlight.Core.Services;

/// <summary>
/// Searchlight was first released under the internal name "BFISearch". PCs that ran those
/// versions keep their data in %LOCALAPPDATA%\BFISearch and look for BFISearch-v*-Setup.exe
/// updates; this class carries them over so an upgrade keeps settings, favourites and the index.
/// </summary>
public static class LegacyInstall
{
    public const string FormerName = "BFISearch";

    /// <summary>
    /// Moves the former data folder into the current one once. Runs before anything else opens
    /// files there; entries that already exist in the new folder (e.g. a fresh logs folder) are kept.
    /// </summary>
    public static void MigrateDataFolder(string? localAppData = null)
    {
        if (localAppData is null && AppPaths.IsDemo)
        {
            return; // a demo copy never touches the real data
        }
        try
        {
            var root = localAppData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var oldDir = Path.Combine(root, FormerName);
            var newDir = Path.Combine(root, LocalDatabaseConfig.ApplicationFolderName);
            if (!Directory.Exists(oldDir) ||
                File.Exists(Path.Combine(newDir, LocalDatabaseConfig.DatabaseFileName)) ||
                File.Exists(Path.Combine(newDir, "settings.json")))
            {
                return; // nothing to carry over, or the new folder is already in use
            }

            if (!Directory.Exists(newDir))
            {
                Directory.Move(oldDir, newDir);
                return;
            }

            foreach (var entry in Directory.EnumerateFileSystemEntries(oldDir))
            {
                var target = Path.Combine(newDir, Path.GetFileName(entry));
                try
                {
                    if (Directory.Exists(entry))
                    {
                        if (!Directory.Exists(target))
                        {
                            Directory.Move(entry, target);
                        }
                    }
                    else if (!File.Exists(target))
                    {
                        File.Move(entry, target);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A locked file stays behind; the index rebuilds itself if it was the database
                }
            }
            try
            {
                Directory.Delete(oldDir, recursive: false);
            }
            catch (IOException)
            {
                // not empty: leave what could not be moved
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
