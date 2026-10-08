namespace PCAnalyzer.Optimization.Actions;

public sealed class SessionOptimizerReadinessAction : IOptimizationAction
{
    public const string ActionId = "SESSION_OPTIMIZER_READINESS";

    public string Id => ActionId;

    public string Name => "Session optimizer";

    public string Description => "Prepares the approved-action boundary for future temporary game-session changes.";

    public OptimizationRiskLevel RiskLevel => OptimizationRiskLevel.Safe;

    public bool IsPersistent => false;

    public bool IsReversible => true;

    public Task<OptimizationAvailability> CanApplyAsync(
        OptimizationContext context,
        CancellationToken cancellationToken) =>
        Task.FromResult(OptimizationAvailability.Available);

    public Task<OptimizationActionResult> ApplyAsync(
        OptimizationContext context,
        CancellationToken cancellationToken) =>
        Task.FromResult(new OptimizationActionResult(
            Id,
            Name,
            RiskLevel,
            OptimizationResultStatus.Skipped,
            context.ActiveGame is null
                ? "No active game was detected. No temporary session change was made."
                : $"{context.ActiveGame.Name} is protected as the active game. No temporary session change was made."));

    public Task<OptimizationActionResult> RestoreAsync(
        OptimizationContext context,
        AppliedOptimizationState state,
        CancellationToken cancellationToken) =>
        Task.FromResult(new OptimizationActionResult(
            Id,
            Name,
            RiskLevel,
            OptimizationResultStatus.Skipped,
            "No temporary session state exists to restore."));
}
