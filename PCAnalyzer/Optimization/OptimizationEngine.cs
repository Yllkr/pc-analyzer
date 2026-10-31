using System.IO;
using PCAnalyzer.Models;
using PCAnalyzer.Services;

namespace PCAnalyzer.Optimization;

public sealed class OptimizationEngine(
    ISettingsService settingsService,
    IApplicationLogger logger,
    OptimizationActionLibrary actionLibrary)
{
    public async Task<OptimizationExecutionResult> ApplyAsync(
        OptimizationPlan plan,
        OptimizationContext context,
        IProgress<OptimizationActionResult>? progress,
        CancellationToken cancellationToken)
    {
        DateTimeOffset startedAt = DateTimeOffset.Now;
        var results = new List<OptimizationActionResult>();
        await logger.LogAsync("INFO", "optimization_started", $"Profile={plan.Profile}", cancellationToken)
            .ConfigureAwait(false);

        try
        {
            settingsService.Save(context.Settings);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            OptimizationActionResult failure = ProfilePersistenceFailure(
                "Settings storage is unavailable, so no Windows changes were attempted.");
            results.Add(failure);
            progress?.Report(failure);
            await logger.LogAsync("ERROR", "optimization_failed", "Settings preflight failed.")
                .ConfigureAwait(false);
            return Complete(plan, context, results, false, startedAt);
        }

        foreach (IOptimizationAction action in plan.Actions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            OptimizationActionResult result = await ExecuteActionAsync(action, context, cancellationToken)
                .ConfigureAwait(false);
            results.Add(result);
            progress?.Report(result);
        }

        bool succeeded = results.All(result => !result.IsFailure);
        if (succeeded)
        {
            PerformanceMode previousMode = context.Settings.AppliedPerformanceMode;
            context.Settings.AppliedPerformanceMode = plan.Profile;
            try
            {
                settingsService.Save(context.Settings);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                context.Settings.AppliedPerformanceMode = previousMode;
                OptimizationActionResult failure = ProfilePersistenceFailure(
                    "Actions were evaluated, but the applied profile could not be persisted. Use Restore if a managed change is listed.");
                results.Add(failure);
                progress?.Report(failure);
                succeeded = false;
            }
        }

        await logger.LogAsync(
                succeeded ? "INFO" : "ERROR",
                "optimization_completed",
                $"Profile={plan.Profile};Succeeded={succeeded};Actions={results.Count}",
                CancellationToken.None)
            .ConfigureAwait(false);
        return Complete(plan, context, results, succeeded, startedAt);
    }

    /// <summary>
    /// Applies one action outside a profile (a tweak card), persisting its rollback state
    /// exactly like a profile apply does. The applied-profile label is not changed.
    /// </summary>
    public Task<OptimizationActionResult> ApplyActionAsync(
        IOptimizationAction action,
        OptimizationContext context,
        CancellationToken cancellationToken) =>
        ExecuteActionAsync(action, context, cancellationToken);

    private async Task<OptimizationActionResult> ExecuteActionAsync(
        IOptimizationAction action,
        OptimizationContext context,
        CancellationToken cancellationToken)
    {
        await logger.LogAsync("INFO", "action_attempted", $"Action={action.Id}", cancellationToken)
            .ConfigureAwait(false);

        OptimizationActionResult result;
        try
        {
            OptimizationAvailability availability = await action
                .CanApplyAsync(context, cancellationToken)
                .ConfigureAwait(false);
            result = availability.CanApply
                ? await action.ApplyAsync(context, cancellationToken).ConfigureAwait(false)
                : new OptimizationActionResult(
                    action.Id,
                    action.Name,
                    action.RiskLevel,
                    availability.UnavailableStatus,
                    availability.Message);

            if (result.Status == OptimizationResultStatus.Applied && result.AppliedState is not null)
            {
                result = await PersistAppliedStateAsync(action, context, result, cancellationToken)
                    .ConfigureAwait(false);
            }
            else if (result.Status == OptimizationResultStatus.Restored)
            {
                result = PersistClearedState(context, result);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            result = new OptimizationActionResult(
                action.Id,
                action.Name,
                action.RiskLevel,
                OptimizationResultStatus.Failed,
                $"The action failed safely: {exception.Message}");
        }

        await logger.LogAsync(
                result.IsFailure ? "ERROR" : "INFO",
                "action_result",
                $"Action={action.Id};Status={result.Status}",
                CancellationToken.None)
            .ConfigureAwait(false);
        return result;
    }

    public Task<IReadOnlyList<OptimizationActionResult>> RestoreAllAsync(
        OptimizationContext context,
        IProgress<OptimizationActionResult>? progress,
        CancellationToken cancellationToken) =>
        RestoreAsync(context, _ => true, progress, cancellationToken);

    /// <summary>
    /// Restores only the saved states selected by <paramref name="include"/>, newest first.
    /// The profile label returns to Balanced once no saved state remains at all.
    /// </summary>
    public async Task<IReadOnlyList<OptimizationActionResult>> RestoreAsync(
        OptimizationContext context,
        Func<AppliedOptimizationState, bool> include,
        IProgress<OptimizationActionResult>? progress,
        CancellationToken cancellationToken)
    {
        var results = new List<OptimizationActionResult>();
        AppliedOptimizationState[] states = context.Settings.AppliedOptimizationStates
            .Where(include)
            .Reverse()
            .ToArray();
        await logger.LogAsync("INFO", "restore_started", $"States={states.Length}", cancellationToken)
            .ConfigureAwait(false);
        foreach (AppliedOptimizationState state in states)
        {
            cancellationToken.ThrowIfCancellationRequested();

            OptimizationActionResult result;
            if (!actionLibrary.TryGet(state.ActionId, out IOptimizationAction? action) || action is null)
            {
                result = new OptimizationActionResult(
                    state.ActionId,
                    state.ActionId,
                    OptimizationRiskLevel.Review,
                    OptimizationResultStatus.Failed,
                    "The saved action is not present in the approved action library.");
            }
            else
            {
                try
                {
                    result = await action.RestoreAsync(context, state, cancellationToken).ConfigureAwait(false);
                    if (result.Status == OptimizationResultStatus.Restored)
                    {
                        result = PersistClearedState(context, result);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    result = new OptimizationActionResult(
                        action.Id,
                        action.Name,
                        action.RiskLevel,
                        OptimizationResultStatus.Failed,
                        $"Restore failed safely: {exception.Message}");
                }
            }

            results.Add(result);
            progress?.Report(result);
            await logger.LogAsync(
                    result.IsFailure ? "ERROR" : "INFO",
                    "restore_result",
                    $"Action={state.ActionId};Status={result.Status}",
                    CancellationToken.None)
                .ConfigureAwait(false);
        }

        if (results.All(result => !result.IsFailure)
            && context.Settings.AppliedOptimizationStates.Count == 0)
        {
            PerformanceMode previousMode = context.Settings.AppliedPerformanceMode;
            context.Settings.AppliedPerformanceMode = PerformanceMode.Balanced;
            try
            {
                settingsService.Save(context.Settings);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                context.Settings.AppliedPerformanceMode = previousMode;
                OptimizationActionResult failure = ProfilePersistenceFailure(
                    "Windows values were restored, but the active-profile label could not be persisted.");
                results.Add(failure);
                progress?.Report(failure);
            }
        }

        await logger.LogAsync(
                results.Any(result => result.IsFailure) ? "ERROR" : "INFO",
                "restore_completed",
                $"RemainingStates={context.Settings.AppliedOptimizationStates.Count}",
                CancellationToken.None)
            .ConfigureAwait(false);
        return results;
    }

    private async Task<OptimizationActionResult> PersistAppliedStateAsync(
        IOptimizationAction action,
        OptimizationContext context,
        OptimizationActionResult result,
        CancellationToken cancellationToken)
    {
        AppliedOptimizationState state = result.AppliedState!;
        AppliedOptimizationState? previousState = context.Settings.AppliedOptimizationStates
            .LastOrDefault(existing => string.Equals(existing.ActionId, action.Id, StringComparison.Ordinal));
        context.Settings.AppliedOptimizationStates.RemoveAll(existing =>
            string.Equals(existing.ActionId, action.Id, StringComparison.Ordinal));
        context.Settings.AppliedOptimizationStates.Add(state);

        try
        {
            settingsService.Save(context.Settings);
            return result;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            OptimizationActionResult rollback = await action
                .RestoreAsync(context, state, CancellationToken.None)
                .ConfigureAwait(false);
            context.Settings.AppliedOptimizationStates.RemoveAll(existing =>
                string.Equals(existing.ActionId, action.Id, StringComparison.Ordinal));
            if (previousState is not null)
            {
                context.Settings.AppliedOptimizationStates.Add(previousState);
            }

            return new OptimizationActionResult(
                action.Id,
                action.Name,
                action.RiskLevel,
                OptimizationResultStatus.Failed,
                rollback.Status == OptimizationResultStatus.Restored
                    ? "The rollback state could not be saved, so the Windows change was immediately restored."
                    : "The rollback state could not be saved and automatic restoration also failed. Review the power configuration.");
        }
    }

    private OptimizationActionResult PersistClearedState(
        OptimizationContext context,
        OptimizationActionResult result)
    {
        AppliedOptimizationState[] removedStates = context.Settings.AppliedOptimizationStates
            .Where(state => string.Equals(state.ActionId, result.ActionId, StringComparison.Ordinal))
            .ToArray();
        context.Settings.AppliedOptimizationStates.RemoveAll(state =>
            string.Equals(state.ActionId, result.ActionId, StringComparison.Ordinal));

        try
        {
            settingsService.Save(context.Settings);
            return result;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            context.Settings.AppliedOptimizationStates.AddRange(removedStates);
            return result with
            {
                Status = OptimizationResultStatus.Failed,
                Message = "The setting was restored, but the saved rollback record could not be updated."
            };
        }
    }

    private static OptimizationActionResult ProfilePersistenceFailure(string message) =>
        new(
            "PROFILE_STATE",
            "Applied profile",
            OptimizationRiskLevel.Safe,
            OptimizationResultStatus.Failed,
            message);

    private static OptimizationExecutionResult Complete(
        OptimizationPlan plan,
        OptimizationContext context,
        IReadOnlyList<OptimizationActionResult> results,
        bool succeeded,
        DateTimeOffset startedAt) =>
        new(
            plan,
            results,
            succeeded,
            context.BeforeSnapshot,
            null,
            startedAt,
            DateTimeOffset.Now);
}
