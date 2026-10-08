using PCAnalyzer.Optimization.Actions;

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
            new SessionOptimizerReadinessAction()
        ];
        _actions = actions.ToDictionary(action => action.Id, StringComparer.Ordinal);
    }

    public IOptimizationAction GetRequired(string actionId) =>
        _actions.TryGetValue(actionId, out IOptimizationAction? action)
            ? action
            : throw new InvalidOperationException($"Approved optimization action '{actionId}' is not registered.");

    public bool TryGet(string actionId, out IOptimizationAction? action) =>
        _actions.TryGetValue(actionId, out action);
}
