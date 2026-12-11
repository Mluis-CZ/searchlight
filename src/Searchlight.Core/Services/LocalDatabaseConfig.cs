namespace Searchlight.Core.Services;

public static class LocalDatabaseConfig
{
    public const string ApplicationFolderName = "Searchlight";
    public const string DatabaseFileName = "index.db";

    public static string GetDefaultDatabasePath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, ApplicationFolderName, DatabaseFileName);
    }

    public static void ValidateLocalDatabasePath(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);

        if (databasePath.StartsWith(@"\\", StringComparison.Ordinal) ||
            databasePath.StartsWith("//", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Non-negotiable rule violation: SQLite index database must NEVER be stored on a UNC network path.");
        }
    }
}
