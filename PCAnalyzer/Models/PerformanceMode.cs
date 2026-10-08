namespace PCAnalyzer.Models;

public enum PerformanceMode
{
    MaximumFps,
    StableFps,
    Balanced,
    LowLatency
}

public sealed record PerformanceModeOption(
    PerformanceMode Mode,
    string DisplayName,
    string Description);

public static class PerformanceModeCatalog
{
    public static IReadOnlyList<PerformanceModeOption> All { get; } =
    [
        new(PerformanceMode.MaximumFps, "Maximum FPS", "Prioritizes peak performance over background convenience."),
        new(PerformanceMode.StableFps, "Stable FPS", "Prioritizes consistent frametimes and stronger 1% lows."),
        new(PerformanceMode.Balanced, "Balanced", "Improves gaming readiness without aggressive system changes."),
        new(PerformanceMode.LowLatency, "Low Latency", "Prioritizes responsive, consistent frame delivery for competitive play.")
    ];

    public static PerformanceModeOption Get(PerformanceMode mode) =>
        All.First(option => option.Mode == mode);
}
