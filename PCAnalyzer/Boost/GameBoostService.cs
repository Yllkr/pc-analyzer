using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using PCAnalyzer.Models;
using PCAnalyzer.Optimization;
using PCAnalyzer.Optimization.Actions;
using PCAnalyzer.Services;

namespace PCAnalyzer.Boost;

public sealed record SuspendedProcess(int ProcessId, string Name, long StartTicks);

/// <summary>
/// Everything a running boost changed, saved to settings as soon as it changes so a crash or
/// power loss can still be undone on the next launch.
/// </summary>
public sealed record BoostSession(
    int GameProcessId,
    string GameName,
    DateTimeOffset StartedAt,
    List<SuspendedProcess> SuspendedProcesses,
    List<string> StoppedServices,
    AppliedOptimizationState? PowerState,
    AppliedOptimizationState? PriorityState);

public sealed record BoostOutcome(IReadOnlyList<string> Log, int Failures);

/// <summary>The Windows operations Game Boost needs, behind an interface so restore can be verified.</summary>
public interface IBoostSystem
{
    long? GetProcessStartTicks(int processId, string name);
    bool Suspend(int processId);
    bool Resume(int processId);
    bool IsServiceRunning(string name);
    void StopService(string name);
    void StartService(string name);
    Task<OptimizationActionResult> RaisePowerPlanAsync(CancellationToken cancellationToken);
    Task<OptimizationActionResult> RestorePowerPlanAsync(AppliedOptimizationState state);
    Task<OptimizationActionResult> RaiseGamePriorityAsync(int processId, string name, CancellationToken cancellationToken);
    Task<OptimizationActionResult> RestoreGamePriorityAsync(AppliedOptimizationState state);
}

public sealed class GameBoostService(IBoostSystem system)
{
    public async Task<(BoostSession Session, BoostOutcome Outcome)> StartAsync(
        int gameProcessId,
        string gameName,
        IReadOnlyList<BoostCandidate> selected,
        Action<BoostSession> persist,
        CancellationToken cancellationToken)
    {
        var log = new List<string>();
        int failures = 0;
        var session = new BoostSession(gameProcessId, gameName, DateTimeOffset.Now, [], [], null, null);
        persist(session);

        foreach (BoostCandidate app in selected.Where(candidate => candidate.Kind == BoostItemKind.App))
        {
            int paused = 0;
            foreach (int processId in app.ProcessIds)
            {
                if (GameBoostPolicy.IsNeverTouched(app.Key) || processId == gameProcessId
                    || system.GetProcessStartTicks(processId, app.Key) is not { } startTicks)
                {
                    continue;
                }

                if (system.Suspend(processId))
                {
                    session.SuspendedProcesses.Add(new SuspendedProcess(processId, app.Key, startTicks));
                    persist(session);
                    paused++;
                }
            }

            if (paused > 0)
            {
                log.Add($"Paused {app.DisplayName} ({paused} process{(paused == 1 ? string.Empty : "es")}).");
            }
            else
            {
                failures++;
                log.Add($"Could not pause {app.DisplayName}; it may have closed or be protected.");
            }
        }

        foreach (BoostCandidate service in selected.Where(candidate => candidate.Kind == BoostItemKind.Service))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (GameBoostPolicy.IsNeverTouched(service.Key) || !system.IsServiceRunning(service.Key))
            {
                continue;
            }

            try
            {
                system.StopService(service.Key);
                session.StoppedServices.Add(service.Key);
                persist(session);
                log.Add($"Paused {service.DisplayName}.");
            }
            catch (Exception exception) when (exception is InvalidOperationException or Win32Exception
                or System.ServiceProcess.TimeoutException)
            {
                failures++;
                log.Add($"Could not pause {service.DisplayName}: {exception.Message}");
            }
        }

        OptimizationActionResult power = await system.RaisePowerPlanAsync(cancellationToken).ConfigureAwait(false);
        session = session with { PowerState = power.AppliedState };
        persist(session);
        log.Add($"Power plan: {power.Message}");
        failures += power.IsFailure ? 1 : 0;

        OptimizationActionResult priority = await system.RaiseGamePriorityAsync(gameProcessId, gameName, cancellationToken)
            .ConfigureAwait(false);
        session = session with { PriorityState = priority.AppliedState };
        persist(session);
        log.Add($"Game priority: {priority.Message}");
        failures += priority.IsFailure ? 1 : 0;

        return (session, new BoostOutcome(log, failures));
    }

    /// <summary>Puts back everything the session changed, in reverse order.</summary>
    public async Task<BoostOutcome> EndAsync(BoostSession session)
    {
        var log = new List<string>();
        int failures = 0;

        if (session.PriorityState is { } priorityState)
        {
            OptimizationActionResult result = await system.RestoreGamePriorityAsync(priorityState).ConfigureAwait(false);
            failures += result.IsFailure ? 1 : 0;
            log.Add($"Game priority: {result.Message}");
        }

        if (session.PowerState is { } powerState)
        {
            OptimizationActionResult result = await system.RestorePowerPlanAsync(powerState).ConfigureAwait(false);
            failures += result.IsFailure ? 1 : 0;
            log.Add($"Power plan: {result.Message}");
        }

        foreach (string service in session.StoppedServices.AsEnumerable().Reverse())
        {
            try
            {
                system.StartService(service);
                log.Add($"Restarted {service}.");
            }
            catch (Exception exception) when (exception is InvalidOperationException or Win32Exception
                or System.ServiceProcess.TimeoutException)
            {
                failures++;
                log.Add($"Could not restart {service}: {exception.Message}");
            }
        }

        int resumed = 0;
        foreach (SuspendedProcess process in session.SuspendedProcesses)
        {
            // Resume only the exact process that was paused, never a new one that reused its ID.
            if (system.GetProcessStartTicks(process.ProcessId, process.Name) != process.StartTicks)
            {
                continue;
            }

            if (system.Resume(process.ProcessId))
            {
                resumed++;
            }
            else
            {
                failures++;
                log.Add($"Could not resume {process.Name} (PID {process.ProcessId}).");
            }
        }

        if (session.SuspendedProcesses.Count > 0)
        {
            log.Add($"Resumed {resumed} paused app process{(resumed == 1 ? string.Empty : "es")}.");
        }

        return new BoostOutcome(log, failures);
    }
}

/// <summary>The real Windows implementation of <see cref="IBoostSystem"/>.</summary>
public sealed class WindowsBoostSystem : IBoostSystem
{
    private const uint ProcessSuspendResume = 0x0800;
    private readonly PowerConfigurationAction _power = new();
    private readonly SessionOptimizerReadinessAction _priority = new();

    public long? GetProcessStartTicks(int processId, string name)
    {
        try
        {
            using Process process = Process.GetProcessById(processId);
            return string.Equals(process.ProcessName, name, StringComparison.OrdinalIgnoreCase)
                ? process.StartTime.ToUniversalTime().Ticks
                : null;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }

    public bool Suspend(int processId) => WithHandle(processId, handle => NtSuspendProcess(handle) == 0);

    public bool Resume(int processId) => WithHandle(processId, handle => NtResumeProcess(handle) == 0);

    public bool IsServiceRunning(string name) => WindowsServiceControl.IsRunning(name);

    public void StopService(string name) => WindowsServiceControl.Stop(name);

    public void StartService(string name) => WindowsServiceControl.Start(name);

    // Fresh settings keep the boost's saved values separate from profile and tweak rollback state.
    public async Task<OptimizationActionResult> RaisePowerPlanAsync(CancellationToken cancellationToken)
    {
        OptimizationContext context = Context(PerformanceMode.MaximumFps, null);
        OptimizationAvailability availability = await _power.CanApplyAsync(context, cancellationToken).ConfigureAwait(false);
        return availability.CanApply
            ? await _power.ApplyAsync(context, cancellationToken).ConfigureAwait(false)
            : new OptimizationActionResult(_power.Id, _power.Name, _power.RiskLevel, availability.UnavailableStatus, availability.Message);
    }

    public Task<OptimizationActionResult> RestorePowerPlanAsync(AppliedOptimizationState state) =>
        _power.RestoreAsync(Context(PerformanceMode.MaximumFps, null), state, CancellationToken.None);

    public Task<OptimizationActionResult> RaiseGamePriorityAsync(int processId, string name, CancellationToken cancellationToken) =>
        _priority.ApplyAsync(Context(PerformanceMode.LowLatency, new GameProcessInfo(processId, name, 0, 0)), cancellationToken);

    public Task<OptimizationActionResult> RestoreGamePriorityAsync(AppliedOptimizationState state) =>
        _priority.RestoreAsync(Context(PerformanceMode.LowLatency, null), state, CancellationToken.None);

    private static OptimizationContext Context(PerformanceMode mode, GameProcessInfo? game) =>
        new(mode, SystemSnapshot.Empty, [], game, new UserSettings());

    private static bool WithHandle(int processId, Func<IntPtr, bool> action)
    {
        IntPtr handle = OpenProcess(ProcessSuspendResume, false, processId);
        if (handle == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            return action(handle);
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("ntdll.dll")]
    private static extern int NtSuspendProcess(IntPtr processHandle);

    [DllImport("ntdll.dll")]
    private static extern int NtResumeProcess(IntPtr processHandle);
}
