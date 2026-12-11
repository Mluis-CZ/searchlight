namespace Searchlight.Core.Preview;

/// <summary>Read access to HKEY_CLASSES_ROOT (abstracted so the lookup is testable).</summary>
public interface IClassesRootReader
{
    bool KeyExists(string key);

    /// <summary>A string value, or the key's default value when <paramref name="name"/> is null.</summary>
    string? GetValue(string key, string? name = null);
}

/// <summary>
/// Finds the Windows preview handler (the one Explorer's preview pane uses) registered for an
/// extension, and accepts it only when it runs out of process: a LocalServer32 (Office's own
/// servers) or a DLL surrogate (prevhost.exe). An in-process handler that hung or crashed would
/// take Searchlight down with it, so those are never used.
/// </summary>
public static class PreviewHandlerLookup
{
    public const string PreviewHandlerShellEx = "{8895b1c6-b41f-4c1c-a562-0d564250836f}";

    public static Guid? Find(string? extension, IClassesRootReader registry)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            return null;
        }
        var ext = extension.StartsWith('.') ? extension : "." + extension;
        var progId = registry.GetValue(ext);

        foreach (var owner in new[] { ext, progId, @"SystemFileAssociations\" + ext })
        {
            if (string.IsNullOrWhiteSpace(owner))
            {
                continue;
            }
            var value = registry.GetValue($@"{owner}\shellex\{PreviewHandlerShellEx}");
            if (Guid.TryParse(value, out var clsid))
            {
                return RunsOutOfProcess(clsid, registry) ? clsid : null;
            }
        }
        return null;
    }

    private static bool RunsOutOfProcess(Guid clsid, IClassesRootReader registry)
    {
        var key = $@"CLSID\{clsid:B}";
        if (registry.KeyExists(key + @"\LocalServer32"))
        {
            return true;
        }
        var appId = registry.GetValue(key, "AppID");
        return appId is not null && registry.GetValue($@"AppID\{appId}", "DllSurrogate") is not null;
    }
}
