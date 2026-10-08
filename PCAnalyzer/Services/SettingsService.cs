using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using PCAnalyzer.Models;

namespace PCAnalyzer.Services;

public sealed class SettingsService : ISettingsService
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _settingsDirectory;
    private readonly string _settingsPath;

    public SettingsService(string? settingsDirectory = null)
    {
        _settingsDirectory = settingsDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PCAnalyzer");
        _settingsPath = Path.Combine(_settingsDirectory, "settings.json");
    }

    public UserSettings Load()
    {
        try
        {
            if (!File.Exists(_settingsPath))
            {
                return new UserSettings();
            }

            string json = File.ReadAllText(_settingsPath);
            UserSettings settings = JsonSerializer.Deserialize<UserSettings>(json, SerializerOptions)
                ?? new UserSettings();
            return Migrate(settings);
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return new UserSettings();
        }
    }

    public void Save(UserSettings settings)
    {
        settings.SchemaVersion = 2;
        settings.LegacyActivePerformanceMode = null;
        settings.AppliedOptimizationStates ??= [];
        Directory.CreateDirectory(_settingsDirectory);

        string temporaryPath = _settingsPath + ".tmp";
        string json = JsonSerializer.Serialize(settings, SerializerOptions);
        File.WriteAllText(temporaryPath, json);
        File.Move(temporaryPath, _settingsPath, true);
    }

    private static UserSettings Migrate(UserSettings settings)
    {
        settings.AppliedOptimizationStates ??= [];

        if (settings.SchemaVersion < 2 && settings.LegacyActivePerformanceMode is { } legacyMode)
        {
            settings.SelectedPerformanceMode = legacyMode;
            settings.AppliedPerformanceMode = legacyMode;
        }

        settings.SchemaVersion = 2;
        settings.LegacyActivePerformanceMode = null;
        return settings;
    }
}
