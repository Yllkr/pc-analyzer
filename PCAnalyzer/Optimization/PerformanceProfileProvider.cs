using PCAnalyzer.Models;
using PCAnalyzer.Optimization.Actions;

namespace PCAnalyzer.Optimization;

public sealed class PerformanceProfileProvider(OptimizationActionLibrary actionLibrary)
{
    private static readonly IReadOnlyDictionary<PerformanceMode, ProfileDefinition> Profiles =
        new Dictionary<PerformanceMode, ProfileDefinition>
        {
            [PerformanceMode.MaximumFps] = new(
                "Maximum FPS",
                [
                    PowerConfigurationAction.ActionId,
                    GameModeDetectionAction.ActionId,
                    BackgroundImpactAssessmentAction.ActionId,
                    SessionOptimizerReadinessAction.ActionId
                ]),
            [PerformanceMode.StableFps] = new(
                "Stable FPS",
                [
                    PowerConfigurationAction.ActionId,
                    GameModeDetectionAction.ActionId,
                    BackgroundImpactAssessmentAction.ActionId,
                    SessionOptimizerReadinessAction.ActionId
                ]),
            [PerformanceMode.Balanced] = new(
                "Balanced",
                [
                    PowerConfigurationAction.ActionId,
                    GameModeDetectionAction.ActionId,
                    SessionOptimizerReadinessAction.ActionId
                ]),
            [PerformanceMode.LowLatency] = new(
                "Low Latency",
                [
                    PowerConfigurationAction.ActionId,
                    GameModeDetectionAction.ActionId,
                    BackgroundImpactAssessmentAction.ActionId,
                    SessionOptimizerReadinessAction.ActionId
                ])
        };

    public OptimizationPlan CreatePlan(PerformanceMode mode)
    {
        ProfileDefinition definition = Profiles[mode];
        IOptimizationAction[] actions = definition.ActionIds
            .Select(actionLibrary.GetRequired)
            .ToArray();
        return new OptimizationPlan(mode, definition.Name, actions);
    }

    private sealed record ProfileDefinition(string Name, IReadOnlyList<string> ActionIds);
}
