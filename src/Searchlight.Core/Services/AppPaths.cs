namespace Searchlight.Core.Services;

/// <summary>
/// Where Searchlight keeps its local data (%LOCALAPPDATA%\Searchlight). Debug builds can be pointed
/// at another folder with SEARCHLIGHT_DEMO_ROOT, to run a clean copy next to the installed one
/// (for screenshots and demos): it then also uses its own single-instance name, no global hotkey,
/// no update checks, no company.json and no migration from the former name.
/// </summary>
public static class AppPaths
{
    public const string DemoRootVariable = "SEARCHLIGHT_DEMO_ROOT";

    /// <summary>The demo data folder, or null in normal use (always null in Release builds).</summary>
    public static string? DemoRoot { get; } = ReadDemoRoot();

    public static bool IsDemo => DemoRoot is not null;

    public static string LocalRoot => DemoRoot ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), LocalDatabaseConfig.ApplicationFolderName);

    private static string? ReadDemoRoot()
    {
#if DEBUG
        var value = Environment.GetEnvironmentVariable(DemoRootVariable);
        return string.IsNullOrWhiteSpace(value) ? null : Path.GetFullPath(value);
#else
        return null;
#endif
    }
}
