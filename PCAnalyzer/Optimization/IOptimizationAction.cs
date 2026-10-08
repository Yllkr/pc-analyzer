namespace PCAnalyzer.Optimization;

public interface IOptimizationAction
{
    string Id { get; }

    string Name { get; }

    string Description { get; }

    OptimizationRiskLevel RiskLevel { get; }

    bool IsPersistent { get; }

    bool IsReversible { get; }

    Task<OptimizationAvailability> CanApplyAsync(
        OptimizationContext context,
        CancellationToken cancellationToken);

    Task<OptimizationActionResult> ApplyAsync(
        OptimizationContext context,
        CancellationToken cancellationToken);

    Task<OptimizationActionResult> RestoreAsync(
        OptimizationContext context,
        AppliedOptimizationState state,
        CancellationToken cancellationToken);
}
