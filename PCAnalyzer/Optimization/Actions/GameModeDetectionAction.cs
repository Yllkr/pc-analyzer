using System.IO;
using Microsoft.Win32;
using PCAnalyzer.Optimization.Tweaks;

namespace PCAnalyzer.Optimization.Actions;

/// <summary>
/// Turns on Windows Game Mode, the same per-user switch as Settings > Gaming > Game Mode,
/// and remembers the previous value so Restore can put it back.
/// </summary>
public sealed class GameModeDetectionAction : ITweak
{
    public const string ActionId = "WINDOWS_GAME_MODE_DETECTION";
    private const string GameBarKeyPath = @"Software\Microsoft\GameBar";
    private const string ValueName = "AutoGameModeEnabled";
    private const string AbsentValue = "absent";

    public string Id => ActionId;

    public string Name => "Windows Game Mode";

    public string Description => "Enables Windows Game Mode (per-user setting) and restores the previous value on request.";

    public string ExpectedBenefit =>
        "Windows gives the game priority for CPU and GPU time and pauses Windows Update installs and driver installs while you play. Usually small; most helpful on busy PCs.";

    public string TradeOff => string.Empty;

    public bool RequiresAdministrator => false;

    public bool RequiresRestart => false;

    public OptimizationRiskLevel RiskLevel => OptimizationRiskLevel.Safe;

    public Task<TweakState> DetectAsync(CancellationToken cancellationToken)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(GameBarKeyPath);
        bool off = (ReadDword(key, ValueName) ?? ReadDword(key, "AllowAutoGameMode")) == 0;
        return Task.FromResult(new TweakState(true, !off, off ? "Off" : "On"));
    }

    public bool IsPersistent => true;

    public bool IsReversible => true;

    public Task<OptimizationAvailability> CanApplyAsync(
        OptimizationContext context,
        CancellationToken cancellationToken) =>
        Task.FromResult(OptimizationAvailability.Available);

    public Task<OptimizationActionResult> ApplyAsync(
        OptimizationContext context,
        CancellationToken cancellationToken) =>
        Task.Run(() => Apply(context, cancellationToken), cancellationToken);

    public Task<OptimizationActionResult> RestoreAsync(
        OptimizationContext context,
        AppliedOptimizationState state,
        CancellationToken cancellationToken) =>
        Task.Run(() => Restore(state), cancellationToken);

    private OptimizationActionResult Apply(OptimizationContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(GameBarKeyPath, true);
            int? value = ReadDword(key, ValueName) ?? ReadDword(key, "AllowAutoGameMode");

            // Windows 10 1703+ and Windows 11 enable Game Mode when the value is absent.
            if (value is null or not 0)
            {
                return Result(OptimizationResultStatus.AlreadyOptimized, "Windows Game Mode is already enabled.");
            }

            string previous = key.GetValue(ValueName) is int existing ? existing.ToString() : AbsentValue;
            key.SetValue(ValueName, 1, RegistryValueKind.DWord);
            if (ReadDword(key, ValueName) != 1)
            {
                return Result(OptimizationResultStatus.Failed, "Windows did not accept the Game Mode change.");
            }

            return Result(
                OptimizationResultStatus.Applied,
                "Windows Game Mode was turned on. The previous setting was saved for Restore.",
                new AppliedOptimizationState(Id, previous, "1", DateTimeOffset.Now, context.Profile));
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return Result(OptimizationResultStatus.Failed, "Windows Game Mode could not be changed for this account.");
        }
    }

    private OptimizationActionResult Restore(AppliedOptimizationState state)
    {
        try
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(GameBarKeyPath, true);
            if (ReadDword(key, ValueName) != 1)
            {
                return Result(
                    OptimizationResultStatus.Restored,
                    "Game Mode was changed outside PCAnalyzer, so it was left as is and the saved state was cleared.");
            }

            if (state.PreviousValue == AbsentValue)
            {
                key.DeleteValue(ValueName, false);
            }
            else if (int.TryParse(state.PreviousValue, out int previous))
            {
                key.SetValue(ValueName, previous, RegistryValueKind.DWord);
            }
            else
            {
                return Result(OptimizationResultStatus.Failed, "The saved Game Mode restore state is invalid.");
            }

            return Result(OptimizationResultStatus.Restored, "The previous Windows Game Mode setting was restored.");
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return Result(OptimizationResultStatus.Failed, "Windows Game Mode could not be restored for this account.");
        }
    }

    private static int? ReadDword(RegistryKey? key, string valueName) =>
        key?.GetValue(valueName) is int value ? value : null;

    private OptimizationActionResult Result(
        OptimizationResultStatus status,
        string message,
        AppliedOptimizationState? state = null) =>
        new(Id, Name, RiskLevel, status, message, state);
}
