namespace PCAnalyzer.Models;

public enum ProcessCategory
{
    WindowsSystem,
    DriverOrHardware,
    Game,
    GameLauncher,
    UserApplication,
    BackgroundUtility,
    Overlay,
    Unknown
}

public enum ProcessRecommendation
{
    Keep,
    Review,
    PotentialGamingImpact,
    SystemCritical
}

public sealed record ProcessClassification(
    ProcessCategory Category,
    ProcessRecommendation Recommendation,
    string Reason,
    bool IsProtected);

public sealed record ProcessCollectionSnapshot(
    int ObservedProcessCount,
    IReadOnlyList<ProcessInfo> Processes);

public sealed record ProcessInfo(
    int Id,
    string Name,
    double CpuUsagePercent,
    long WorkingSetBytes,
    ProcessCategory Category,
    ProcessRecommendation Recommendation,
    string ClassificationReason,
    bool IsProtected)
{
    public string CaptureDisplay => $"{Name} (PID {Id}) — {CategoryDisplay}";

    public string CategoryDisplay => Category switch
    {
        ProcessCategory.WindowsSystem => "Windows System",
        ProcessCategory.DriverOrHardware => "Driver / Hardware",
        ProcessCategory.GameLauncher => "Game Launcher",
        ProcessCategory.UserApplication => "User Application",
        ProcessCategory.BackgroundUtility => "Background Utility",
        _ => Category.ToString()
    };

    public string RecommendationDisplay => Recommendation switch
    {
        ProcessRecommendation.PotentialGamingImpact => "Potential Gaming Impact",
        ProcessRecommendation.SystemCritical => "System Critical",
        _ => Recommendation.ToString()
    };

    public string MemoryDisplay => ByteSizeFormatter.Format(WorkingSetBytes);
}
