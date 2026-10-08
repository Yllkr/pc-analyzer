using PCAnalyzer.Models;

namespace PCAnalyzer.Optimization.Actions;

public sealed class BackgroundImpactAssessmentAction : IOptimizationAction
{
    public const string ActionId = "BACKGROUND_IMPACT_ASSESSMENT";

    public string Id => ActionId;

    public string Name => "Background applications";

    public string Description => "Identifies known user applications for future, explicitly approved session management.";

    public OptimizationRiskLevel RiskLevel => OptimizationRiskLevel.Review;

    public bool IsPersistent => false;

    public bool IsReversible => false;

    public Task<OptimizationAvailability> CanApplyAsync(
        OptimizationContext context,
        CancellationToken cancellationToken) =>
        Task.FromResult(OptimizationAvailability.Available);

    public Task<OptimizationActionResult> ApplyAsync(
        OptimizationContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        ProcessInfo[] candidates = context.Processes
            .Where(process =>
                process.Recommendation == ProcessRecommendation.PotentialGamingImpact
                && !process.IsProtected
                && process.Category != ProcessCategory.Game
                && process.Id != context.ActiveGame?.ProcessId
                && !string.Equals(process.Name, "PCAnalyzer", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(process => process.CpuUsagePercent)
            .ThenByDescending(process => process.WorkingSetBytes)
            .Take(6)
            .ToArray();

        OptimizationActionResult result;
        if (candidates.Length == 0)
        {
            result = Result(
                OptimizationResultStatus.AlreadyOptimized,
                "No known non-essential background applications currently require review.");
        }
        else
        {
            string names = string.Join(", ", candidates.Select(process => process.Name).Distinct(StringComparer.OrdinalIgnoreCase));
            result = Result(
                OptimizationResultStatus.RequiresUserApproval,
                $"Review {candidates.Length} potential background-impact processes: {names}. Nothing was closed.");
        }

        return Task.FromResult(result);
    }

    public Task<OptimizationActionResult> RestoreAsync(
        OptimizationContext context,
        AppliedOptimizationState state,
        CancellationToken cancellationToken) =>
        Task.FromResult(Result(
            OptimizationResultStatus.Skipped,
            "Background assessment never closes a process and requires no restore."));

    private OptimizationActionResult Result(OptimizationResultStatus status, string message) =>
        new(Id, Name, RiskLevel, status, message);
}
