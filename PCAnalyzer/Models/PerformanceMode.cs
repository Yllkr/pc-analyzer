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
        new(PerformanceMode.MaximumFps, "Maximum FPS", "High performance power plan, Game Mode on, and above-normal CPU priority for the selected game."),
        new(PerformanceMode.StableFps, "Stable FPS", "Keeps your power plan, turns Game Mode on, and gives the selected game above-normal CPU priority."),
        new(PerformanceMode.Balanced, "Balanced", "Undoes PCAnalyzer's power-plan and priority changes and keeps Game Mode on."),
        new(PerformanceMode.LowLatency, "Low Latency", "High performance power plan, Game Mode on, and high CPU priority for the selected game.")
    ];

    public static PerformanceModeOption Get(PerformanceMode mode) =>
        All.First(option => option.Mode == mode);
}
