using PCAnalyzer.Models;

namespace PCAnalyzer.Services;

public interface ISettingsService
{
    UserSettings Load();

    void Save(UserSettings settings);
}
