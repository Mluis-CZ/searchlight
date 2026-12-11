using System.Text.Json;
using Searchlight.Core.Models;

namespace Searchlight.Core.Services;

/// <summary>
/// Loads and saves launcher user preferences to a local JSON file.
/// Always local; never touches network storage.
/// </summary>
public sealed class UserSettingsService : IUserSettingsService
{
    private const string SettingsFileName = "settings.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _settingsPath;

    public UserSettingsService(string? settingsPath = null)
    {
        _settingsPath = settingsPath ?? GetDefaultSettingsPath();
    }

    public UserSettings Current { get; private set; } = new();

    public static string GetDefaultSettingsPath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, LocalDatabaseConfig.ApplicationFolderName, SettingsFileName);
    }

    public void Load()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                Current = JsonSerializer.Deserialize<UserSettings>(File.ReadAllText(_settingsPath)) ?? new UserSettings();
                return;
            }
        }
        catch
        {
            // Corrupt or unreadable settings file must never break launch
        }

        Current = new UserSettings();
    }

    public void Save()
    {
        try
        {
            var directory = Path.GetDirectoryName(_settingsPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(_settingsPath, JsonSerializer.Serialize(Current, JsonOptions));
        }
        catch
        {
            // Best-effort persistence; settings failure must not crash the app
        }
    }
}
