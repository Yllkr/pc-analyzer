namespace PCAnalyzer.Models;

public sealed record StartupApp(
    string Name,
    string Publisher,
    string StartupMethod,
    bool IsEnabled,
    string Command,
    ProcessCategory Category,
    string GamingRelevance,
    string Recommendation)
{
    public string StatusDisplay => IsEnabled ? "Enabled" : "Disabled";

    public string CategoryDisplay => Category switch
    {
        ProcessCategory.WindowsSystem => "Windows System",
        ProcessCategory.DriverOrHardware => "Driver / Hardware",
        ProcessCategory.GameLauncher => "Game Launcher",
        ProcessCategory.UserApplication => "User Application",
        ProcessCategory.BackgroundUtility => "Background Utility",
        _ => Category.ToString()
    };
}
