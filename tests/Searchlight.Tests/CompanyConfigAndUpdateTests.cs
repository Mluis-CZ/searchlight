using Searchlight.Core.Services;

namespace Searchlight.Tests;

public sealed class CompanyConfigAndUpdateTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "Searchlight_Company_" + Guid.NewGuid().ToString("N"));

    public CompanyConfigAndUpdateTests() => Directory.CreateDirectory(_tempDir);

    [Fact]
    public void Installer_WithoutSignature_IsRefused()
    {
        // A fake "installer" dropped in the update folder: plain bytes named like the real one
        var fake = Path.Combine(_tempDir, "Searchlight-v9.9.9-Setup.exe");
        File.WriteAllBytes(fake, [0x4D, 0x5A, 0x90, 0x00, 1, 2, 3, 4]);

        Assert.NotEqual(InstallerSignature.Result.Trusted, InstallerSignature.Check(fake));
    }

    [Fact]
    public void Installer_SignedByAnotherPublisher_IsRefused()
    {
        // The .NET host is validly signed by Microsoft: intact signature, but not our publisher
        var signedByOthers = Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "System.Private.CoreLib.dll");

        Assert.Equal(InstallerSignature.Result.OtherPublisher, InstallerSignature.Check(signedByOthers));
        Assert.Equal(InstallerSignature.Result.Trusted,
            InstallerSignature.Check(signedByOthers, [new System.Security.Cryptography.X509Certificates.X509Certificate2(
#pragma warning disable SYSLIB0057
                System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(signedByOthers)).Thumbprint]));
#pragma warning restore SYSLIB0057
    }

    [Fact]
    public void CompanyConfig_OutsideProgramData_IsTrusted() =>
        Assert.True(CompanyConfig.IsManagedByAdmins(Path.Combine(_tempDir, CompanyConfig.FileName)));

    [Fact]
    public async Task Apply_AddsMissingRoots_MergesExclusions_OncePerVersion()
    {
        var repo = new SQLiteIndexRepository(Path.Combine(_tempDir, "index.db"));
        await repo.InitializeAsync();
        var roots = new SearchRootService(repo);
        var settings = new UserSettingsService(Path.Combine(_tempDir, "settings.json"));
        settings.Current.GlobalExcludedExtensions = ".mine";
        var userRoot = await roots.AddRootAsync("User Share", @"\\fs99\user");

        var configPath = Path.Combine(_tempDir, CompanyConfig.FileName);
        await File.WriteAllTextAsync(configPath, """
            // comments allowed
            {
              "Version": 1,
              "Roots": [
                { "Name": "Managed", "Path": "\\\\server\\managed", "ExcludedExtensions": ".xmp" },
                { "Name": "Renamed by user", "Path": "\\\\fs99\\user\\", "ExcludedPrefixes": "~$" }
              ],
              "GlobalExcludedExtensions": ".bak, .MINE",
              "UpdateFolder": "\\\\server\\IT\\Searchlight",
            }
            """);

        var config = CompanyConfig.TryLoad([Path.Combine(_tempDir, "missing.json"), configPath])!;
        Assert.True(await config.ApplyAsync(roots, settings));

        var all = await roots.GetAllRootsAsync();
        Assert.Contains(all, r => r.Path == @"\\server\managed" && r.ExcludedExtensions.Contains(".xmp"));
        var existing = all.Single(r => r.Id == userRoot.Id);
        Assert.Equal("User Share", existing.Name);          // user's name kept
        Assert.Contains("~$", existing.ExcludedPrefixes);   // company exclusion merged
        Assert.Equal(".mine, .bak", settings.Current.GlobalExcludedExtensions);
        Assert.Equal(@"\\server\IT\Searchlight", settings.Current.UpdateFolder);

        // Same version again: no-op, even if the user removed the managed root meanwhile
        await roots.RemoveRootAsync(all.Single(r => r.Path == @"\\server\managed").Id);
        Assert.False(await config.ApplyAsync(roots, settings));
        Assert.DoesNotContain(await roots.GetAllRootsAsync(), r => r.Path == @"\\server\managed");
    }

    [Fact]
    public void TryLoad_MalformedFile_ReturnsNull()
    {
        var path = Path.Combine(_tempDir, "bad.json");
        File.WriteAllText(path, "{ not json");
        Assert.Null(CompanyConfig.TryLoad([path]));
    }

    [Fact]
    public void FindNewer_PicksHighestNewerInstaller_IgnoresOthers()
    {
        foreach (var name in new[] { "Searchlight-v0.1.8-Setup.exe", "Searchlight-v0.1.10-Setup.exe", "Searchlight-v0.2.0-Setup.exe", "Searchlight-v0.3-beta-Setup.exe", "notes.txt" })
        {
            File.WriteAllText(Path.Combine(_tempDir, name), "");
        }

        var update = UpdateChecker.FindNewer(_tempDir, new Version(0, 1, 9, 0));

        Assert.NotNull(update);
        Assert.Equal(new Version(0, 2, 0), update!.Version);
        Assert.Null(UpdateChecker.FindNewer(_tempDir, new Version(0, 2, 0, 0)));   // same version is not "newer"
        Assert.Null(UpdateChecker.FindNewer(Path.Combine(_tempDir, "offline"), new Version(0, 1)));
    }

    public void Dispose()
    {
        try
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }
}
