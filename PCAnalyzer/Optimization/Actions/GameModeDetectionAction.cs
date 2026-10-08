using Microsoft.Win32;

namespace PCAnalyzer.Optimization.Actions;

public sealed class GameModeDetectionAction : IOptimizationAction
{
    public const string ActionId = "WINDOWS_GAME_MODE_DETECTION";
    private const string GameBarKeyPath = @"Software\Microsoft\GameBar";

    public string Id => ActionId;

    public string Name => "Windows Game Mode";

    public string Description => "Detects Game Mode without changing undocumented Registry values.";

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
        Task.Run(() => Detect(cancellationToken), cancellationToken);

    public Task<OptimizationActionResult> RestoreAsync(
        OptimizationContext context,
        AppliedOptimizationState state,
        CancellationToken cancellationToken) =>
        Task.FromResult(Result(
            OptimizationResultStatus.Skipped,
            "Game Mode detection does not modify Windows and requires no restore."));

    private OptimizationActionResult Detect(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(GameBarKeyPath, false);
            int? value = ReadDword(key, "AutoGameModeEnabled")
                ?? ReadDword(key, "AllowAutoGameMode");

            return value switch
            {
                1 => Result(OptimizationResultStatus.AlreadyOptimized, "Windows Game Mode is reported as enabled."),
                0 => Result(
                    OptimizationResultStatus.Unsupported,
                    "Game Mode appears disabled. This version is detection-only; enable it in Windows Settings > Gaming > Game Mode."),
                _ => Result(
                    OptimizationResultStatus.Unsupported,
                    "Windows did not expose a reliable Game Mode state. No Registry value was changed.")
            };
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return Result(OptimizationResultStatus.Unsupported, "Windows Game Mode state could not be read.");
        }
    }

    private static int? ReadDword(RegistryKey? key, string valueName) =>
        key?.GetValue(valueName) is int value ? value : null;

    private OptimizationActionResult Result(OptimizationResultStatus status, string message) =>
        new(Id, Name, RiskLevel, status, message);
}
