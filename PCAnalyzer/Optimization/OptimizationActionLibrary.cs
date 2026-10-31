using PCAnalyzer.Optimization.Actions;
using PCAnalyzer.Optimization.Tweaks;

namespace PCAnalyzer.Optimization;

public sealed class OptimizationActionLibrary
{
    private readonly IReadOnlyDictionary<string, IOptimizationAction> _actions;

    public OptimizationActionLibrary(IEnumerable<IOptimizationAction>? approvedActions = null)
    {
        IOptimizationAction[] actions = approvedActions?.ToArray() ??
        [
            new PowerConfigurationAction(),
            new GameModeDetectionAction(),
            new BackgroundImpactAssessmentAction(),
            new SessionOptimizerReadinessAction(),
            new HardwareGpuSchedulingTweak(),
            new VisualEffectsTweak(),
            new GameDvrTweak(),
            new MouseAccelerationTweak(),
            new MemoryIntegrityTweak(),
            new BackgroundServicesTweak(),
            new BackgroundAppsTweak()
        ];
        _actions = actions.ToDictionary(action => action.Id, StringComparer.Ordinal);
        Tweaks = actions.OfType<ITweak>()
            .OrderBy(tweak => tweak.RiskLevel)
            .ToArray();
    }

    /// <summary>Actions shown as cards in the Tweaks tab, Safe first, in registration order.</summary>
    public IReadOnlyList<ITweak> Tweaks { get; }

    public IOptimizationAction GetRequired(string actionId) =>
        _actions.TryGetValue(actionId, out IOptimizationAction? action)
            ? action
            : throw new InvalidOperationException($"Approved optimization action '{actionId}' is not registered.");

    public bool TryGet(string actionId, out IOptimizationAction? action) =>
        _actions.TryGetValue(actionId, out action);
}
