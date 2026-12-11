using System.Text.RegularExpressions;

namespace Searchlight.Core.Services;

public sealed record AvailableUpdate(Version Version, string InstallerPath);

/// <summary>
/// Looks for a newer "Searchlight-vX.Y.Z-Setup.exe" in the IT update folder. IT publishes
/// an update by simply copying the new installer there. Runs in the background only —
/// never on launcher activation or during search.
/// </summary>
public static partial class UpdateChecker
{
    // BFISearch-v… is the installer's former name, still accepted so either name works on the share
    [GeneratedRegex(@"^(Searchlight|BFISearch)-v(?<v>\d+(\.\d+){1,3})-Setup\.exe$", RegexOptions.IgnoreCase)]
    private static partial Regex InstallerName();

    public static AvailableUpdate? FindNewer(string? updateFolder, Version current)
    {
        if (string.IsNullOrWhiteSpace(updateFolder))
        {
            return null;
        }

        try
        {
            if (!Directory.Exists(updateFolder))
            {
                return null;
            }

            AvailableUpdate? best = null;
            foreach (var path in Directory.EnumerateFiles(updateFolder, "*-v*-Setup.exe"))
            {
                var match = InstallerName().Match(Path.GetFileName(path));
                if (match.Success && Version.TryParse(match.Groups["v"].Value, out var version) &&
                    Normalize(version) > Normalize(current) && (best is null || version > best.Version))
                {
                    best = new AvailableUpdate(version, path);
                }
            }
            return best;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null; // share offline — just try again later
        }
    }

    /// <summary>Treats 0.1.9 and 0.1.9.0 as equal (missing parts = 0).</summary>
    private static Version Normalize(Version v) =>
        new(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));
}
