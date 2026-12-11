using System.Text.Json;
using Searchlight.Core.Models;

namespace Searchlight.Core.Services;

/// <summary>
/// IT-managed defaults (company.json) so every PC gets the same locations and exclusions
/// without manual setup. Looked up in %ProgramData%\Searchlight (GPO/IT deploy) first,
/// then next to the executable (shipped by the installer). Local files only — never read
/// from a network share, so startup and search stay network-free.
///
/// Additive by design: managed roots are added if missing and exclusions are merged in;
/// nothing the user added is ever removed. Re-applied only when IT bumps "Version".
/// </summary>
public sealed class CompanyConfig
{
    public const string FileName = "company.json";

    public int Version { get; set; }
    public List<CompanyRoot> Roots { get; set; } = [];
    public string GlobalExcludedExtensions { get; set; } = string.Empty;
    public string GlobalExcludedPrefixes { get; set; } = string.Empty;
    /// <summary>Folder (usually UNC) where IT drops new Searchlight-vX.Y.Z-Setup.exe files.</summary>
    public string? UpdateFolder { get; set; }

    public sealed class CompanyRoot
    {
        public string Name { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public string ExcludedExtensions { get; set; } = string.Empty;
        public string ExcludedPrefixes { get; set; } = string.Empty;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static IEnumerable<string> DefaultSearchPaths()
    {
        yield return System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Searchlight", FileName);
        yield return System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), LegacyInstall.FormerName, FileName);
        yield return System.IO.Path.Combine(AppContext.BaseDirectory, FileName);
    }

    /// <summary>First readable config wins; null when none exists or it's malformed.</summary>
    public static CompanyConfig? TryLoad(IEnumerable<string>? paths = null)
    {
        foreach (var path in paths ?? DefaultSearchPaths())
        {
            try
            {
                if (File.Exists(path) && IsManagedByAdmins(path))
                {
                    return JsonSerializer.Deserialize<CompanyConfig>(File.ReadAllText(path), JsonOptions);
                }
            }
            catch
            {
                // Malformed company file must never block startup — fall through to the next
            }
        }
        return null;
    }

    /// <summary>
    /// %ProgramData% lets any local user create folders, so on a shared PC another user could plant
    /// a company.json there (e.g. pointing updates at their own share). Only trust one in ProgramData
    /// whose owner is Administrators, SYSTEM or TrustedInstaller; the copy next to the exe lives in
    /// this user's own install folder and is trusted as before.
    /// </summary>
    internal static bool IsManagedByAdmins(string path)
    {
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(programData) ||
            !System.IO.Path.GetFullPath(path).StartsWith(programData + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        try
        {
            var owner = new FileInfo(path).GetAccessControl()
                .GetOwner(typeof(System.Security.Principal.SecurityIdentifier)) as System.Security.Principal.SecurityIdentifier;
            return owner is not null &&
                (owner.IsWellKnown(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid) ||
                 owner.IsWellKnown(System.Security.Principal.WellKnownSidType.LocalSystemSid) ||
                 owner.Value.StartsWith("S-1-5-80-956008885-", StringComparison.Ordinal)); // NT SERVICE\TrustedInstaller
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Applies the config once per Version. Returns true if anything was applied.</summary>
    public async Task<bool> ApplyAsync(ISearchRootService rootService, IUserSettingsService settings, CancellationToken cancellationToken = default)
    {
        if (Version <= settings.Current.CompanyConfigAppliedVersion)
        {
            return false;
        }

        var existing = await rootService.GetAllRootsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var root in Roots.Where(r => !string.IsNullOrWhiteSpace(r.Path)))
        {
            var match = existing.FirstOrDefault(e => string.Equals(
                e.Path.TrimEnd('\\'), root.Path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                await rootService.AddRootAsync(
                    string.IsNullOrWhiteSpace(root.Name) ? root.Path : root.Name,
                    root.Path, root.ExcludedExtensions, root.ExcludedPrefixes, cancellationToken).ConfigureAwait(false);
            }
            else if (root.ExcludedExtensions.Length > 0 || root.ExcludedPrefixes.Length > 0)
            {
                await rootService.UpdateRootAsync(match.Id, match.Name, match.Path,
                    MergeList(match.ExcludedExtensions, root.ExcludedExtensions),
                    MergeList(match.ExcludedPrefixes, root.ExcludedPrefixes), cancellationToken).ConfigureAwait(false);
            }
        }

        var s = settings.Current;
        s.GlobalExcludedExtensions = MergeList(s.GlobalExcludedExtensions, GlobalExcludedExtensions);
        s.GlobalExcludedPrefixes = MergeList(s.GlobalExcludedPrefixes, GlobalExcludedPrefixes);
        if (!string.IsNullOrWhiteSpace(UpdateFolder))
        {
            s.UpdateFolder = UpdateFolder;
        }
        s.CompanyConfigAppliedVersion = Version;
        settings.Save();
        return true;
    }

    /// <summary>Case-insensitive union of two comma-separated lists, preserving the user's order.</summary>
    public static string MergeList(string? user, string? company)
    {
        var items = new List<string>();
        foreach (var item in $"{user},{company}".Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!items.Contains(item, StringComparer.OrdinalIgnoreCase))
            {
                items.Add(item);
            }
        }
        return string.Join(", ", items);
    }
}
