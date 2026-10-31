using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using PCAnalyzer.Models;

namespace PCAnalyzer.Optimization.Actions;

/// <summary>
/// Raises the CPU scheduling priority of the selected game for this session. The change
/// lives only as long as the game process, and Restore puts the previous priority back.
/// Realtime is never used; other processes are never touched.
/// </summary>
public sealed class SessionOptimizerReadinessAction : IOptimizationAction
{
    public const string ActionId = "SESSION_OPTIMIZER_READINESS";

    public string Id => ActionId;

    public string Name => "Game CPU priority";

    public string Description => "Raises the selected game's CPU priority for this session and restores it on request.";

    public OptimizationRiskLevel RiskLevel => OptimizationRiskLevel.Safe;

    public bool IsPersistent => true;

    public bool IsReversible => true;

    public static ProcessPriorityClass? TargetPriority(PerformanceMode mode) => mode switch
    {
        PerformanceMode.LowLatency => ProcessPriorityClass.High,
        PerformanceMode.MaximumFps or PerformanceMode.StableFps => ProcessPriorityClass.AboveNormal,
        _ => null
    };

    public Task<OptimizationAvailability> CanApplyAsync(
        OptimizationContext context,
        CancellationToken cancellationToken) =>
        Task.FromResult(OptimizationAvailability.Available);

    public async Task<OptimizationActionResult> ApplyAsync(
        OptimizationContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AppliedOptimizationState? managedState = context.Settings.AppliedOptimizationStates
            .LastOrDefault(state => string.Equals(state.ActionId, Id, StringComparison.Ordinal));

        if (TargetPriority(context.Profile) is not { } target)
        {
            return managedState is null
                ? Result(OptimizationResultStatus.AlreadyOptimized, "This profile keeps the game at its normal priority.")
                : await RestoreAsync(context, managedState, cancellationToken).ConfigureAwait(false);
        }

        if (context.ActiveGame is not { } game)
        {
            return Result(
                OptimizationResultStatus.Skipped,
                "No running game was selected. Pick your game in Live Monitor or Game Benchmark, then apply again.");
        }

        // A previous boost on another game is undone before boosting this one.
        if (managedState is not null && ParseState(managedState) is { } previous && previous.ProcessId != game.ProcessId)
        {
            await RestoreAsync(context, managedState, cancellationToken).ConfigureAwait(false);
            managedState = null;
        }

        try
        {
            using Process process = Process.GetProcessById(game.ProcessId);
            if (!string.Equals(process.ProcessName, game.Name, StringComparison.OrdinalIgnoreCase))
            {
                return Result(OptimizationResultStatus.Skipped, "The selected game is no longer running.");
            }

            ProcessPriorityClass current = process.PriorityClass;
            if (current == target)
            {
                return Result(
                    OptimizationResultStatus.AlreadyOptimized,
                    $"{game.Name} already runs at {Describe(target)} priority.");
            }

            // Keep the originally captured priority when re-applying to the same game.
            string original = managedState is not null && ParseState(managedState) is { } saved
                ? saved.Priority.ToString()
                : current.ToString();
            process.PriorityClass = target;
            process.Refresh();
            if (process.PriorityClass != target)
            {
                return Result(OptimizationResultStatus.Failed, $"Windows did not accept the priority change for {game.Name}.");
            }

            string value = string.Join('|', game.ProcessId.ToString(CultureInfo.InvariantCulture), game.Name, original);
            return Result(
                OptimizationResultStatus.Applied,
                $"{game.Name} now runs at {Describe(target)} CPU priority for this session (was {Describe(Enum.Parse<ProcessPriorityClass>(original))}).",
                new AppliedOptimizationState(Id, value, target.ToString(), DateTimeOffset.Now, context.Profile));
        }
        catch (ArgumentException)
        {
            return Result(OptimizationResultStatus.Skipped, "The selected game is no longer running.");
        }
        catch (Win32Exception)
        {
            return Result(
                OptimizationResultStatus.Unsupported,
                $"{game.Name} does not allow priority changes (often due to anti-cheat). Nothing was changed.");
        }
    }

    public Task<OptimizationActionResult> RestoreAsync(
        OptimizationContext context,
        AppliedOptimizationState state,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ParseState(state) is not { } saved)
        {
            return Task.FromResult(Result(OptimizationResultStatus.Restored, "The saved priority state was invalid and was cleared."));
        }

        try
        {
            using Process process = Process.GetProcessById(saved.ProcessId);
            if (!string.Equals(process.ProcessName, saved.Name, StringComparison.OrdinalIgnoreCase)
                || process.PriorityClass.ToString() != state.AppliedValue)
            {
                return Task.FromResult(Result(
                    OptimizationResultStatus.Restored,
                    $"{saved.Name} has closed or its priority was changed elsewhere; nothing needed restoring."));
            }

            process.PriorityClass = saved.Priority;
            return Task.FromResult(Result(
                OptimizationResultStatus.Restored,
                $"{saved.Name} is back at {Describe(saved.Priority)} priority."));
        }
        catch (ArgumentException)
        {
            return Task.FromResult(Result(
                OptimizationResultStatus.Restored,
                $"{saved.Name} has closed, so its priority already reset."));
        }
        catch (Win32Exception)
        {
            return Task.FromResult(Result(OptimizationResultStatus.Failed, $"The priority of {saved.Name} could not be restored."));
        }
    }

    private static (int ProcessId, string Name, ProcessPriorityClass Priority)? ParseState(AppliedOptimizationState state)
    {
        string[] parts = state.PreviousValue.Split('|');
        return parts.Length == 3
            && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int processId)
            && Enum.TryParse(parts[2], out ProcessPriorityClass priority)
                ? (processId, parts[1], priority)
                : null;
    }

    private static string Describe(ProcessPriorityClass priority) => priority switch
    {
        ProcessPriorityClass.AboveNormal => "above-normal",
        ProcessPriorityClass.BelowNormal => "below-normal",
        _ => priority.ToString().ToLowerInvariant()
    };

    private OptimizationActionResult Result(
        OptimizationResultStatus status,
        string message,
        AppliedOptimizationState? state = null) =>
        new(Id, Name, RiskLevel, status, message, state);
}
