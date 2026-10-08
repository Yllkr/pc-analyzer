using PCAnalyzer.Models;

namespace PCAnalyzer.Optimization;

public enum OptimizationRiskLevel
{
    Safe,
    Review,
    Advanced,
    NeverAutomatic
}

public enum OptimizationResultStatus
{
    Applied,
    AlreadyOptimized,
    Restored,
    Skipped,
    Unsupported,
    Failed,
    RequiresRestart,
    RequiresUserApproval
}

public sealed record AppliedOptimizationState(
    string ActionId,
    string PreviousValue,
    string AppliedValue,
    DateTimeOffset AppliedAt,
    PerformanceMode Profile);

public sealed record OptimizationAvailability(
    bool CanApply,
    OptimizationResultStatus UnavailableStatus,
    string Message)
{
    public static OptimizationAvailability Available { get; } =
        new(true, OptimizationResultStatus.Skipped, string.Empty);
}

public sealed record OptimizationActionResult(
    string ActionId,
    string ActionName,
    OptimizationRiskLevel RiskLevel,
    OptimizationResultStatus Status,
    string Message,
    AppliedOptimizationState? AppliedState = null)
{
    public bool IsFailure => Status == OptimizationResultStatus.Failed;

    public string RiskDisplay => RiskLevel switch
    {
        OptimizationRiskLevel.NeverAutomatic => "Never Automatic",
        _ => RiskLevel.ToString()
    };

    public string StatusDisplay => Status switch
    {
        OptimizationResultStatus.AlreadyOptimized => "Already Optimized",
        OptimizationResultStatus.RequiresRestart => "Restart Required",
        OptimizationResultStatus.RequiresUserApproval => "Review Required",
        _ => Status.ToString()
    };
}

public sealed record OptimizationContext(
    PerformanceMode Profile,
    SystemSnapshot BeforeSnapshot,
    IReadOnlyList<ProcessInfo> Processes,
    GameProcessInfo? ActiveGame,
    UserSettings Settings);

public sealed record OptimizationPlan(
    PerformanceMode Profile,
    string Name,
    IReadOnlyList<IOptimizationAction> Actions);

public sealed record OptimizationExecutionResult(
    OptimizationPlan Plan,
    IReadOnlyList<OptimizationActionResult> ActionResults,
    bool Succeeded,
    SystemSnapshot BeforeSnapshot,
    SystemSnapshot? AfterSnapshot,
    DateTimeOffset StartedAt,
    DateTimeOffset CompletedAt);
