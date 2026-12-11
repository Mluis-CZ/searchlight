using Searchlight.Core.Services;

namespace Searchlight.Tests;

/// <summary>Upgrades from builds released under the former internal name keep their data and updates.</summary>
public sealed class LegacyInstallTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sl-legacy-" + Guid.NewGuid().ToString("N"));

    public LegacyInstallTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void FormerDataFolder_IsMovedOver()
    {
        var old = Path.Combine(_root, LegacyInstall.FormerName);
        Directory.CreateDirectory(Path.Combine(old, "logs"));
        File.WriteAllText(Path.Combine(old, "settings.json"), "{}");
        File.WriteAllText(Path.Combine(old, "index.db"), "db");

        LegacyInstall.MigrateDataFolder(_root);

        var current = Path.Combine(_root, LocalDatabaseConfig.ApplicationFolderName);
        Assert.True(File.Exists(Path.Combine(current, "settings.json")));
        Assert.True(File.Exists(Path.Combine(current, "index.db")));
        Assert.False(Directory.Exists(old));
    }

    [Fact]
    public void FormerDataFolder_IsMerged_WhenOnlyALogsFolderWasCreatedFirst()
    {
        var old = Path.Combine(_root, LegacyInstall.FormerName);
        Directory.CreateDirectory(old);
        File.WriteAllText(Path.Combine(old, "settings.json"), "{\"old\":true}");
        var current = Path.Combine(_root, LocalDatabaseConfig.ApplicationFolderName);
        Directory.CreateDirectory(Path.Combine(current, "logs"));

        LegacyInstall.MigrateDataFolder(_root);

        Assert.Equal("{\"old\":true}", File.ReadAllText(Path.Combine(current, "settings.json")));
    }

    [Fact]
    public void ExistingData_IsNeverOverwritten()
    {
        var old = Path.Combine(_root, LegacyInstall.FormerName);
        Directory.CreateDirectory(old);
        File.WriteAllText(Path.Combine(old, "settings.json"), "old");
        var current = Path.Combine(_root, LocalDatabaseConfig.ApplicationFolderName);
        Directory.CreateDirectory(current);
        File.WriteAllText(Path.Combine(current, "settings.json"), "new");

        LegacyInstall.MigrateDataFolder(_root);

        Assert.Equal("new", File.ReadAllText(Path.Combine(current, "settings.json")));
        Assert.True(Directory.Exists(old));
    }

    [Fact]
    public void UpdateChecker_AcceptsCurrentAndFormerInstallerNames()
    {
        File.WriteAllText(Path.Combine(_root, "BFISearch-v0.2.0-Setup.exe"), "");
        File.WriteAllText(Path.Combine(_root, "Searchlight-v0.3.0-Setup.exe"), "");
        File.WriteAllText(Path.Combine(_root, "Other-v9.0.0-Setup.exe"), "");

        var update = UpdateChecker.FindNewer(_root, new Version(0, 1, 20));

        Assert.NotNull(update);
        Assert.Equal(new Version(0, 3, 0), update.Version);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
        }
    }
}
