using PCAnalyzer.Models;

namespace PCAnalyzer.Services;

public sealed class ScanService(
    IProcessMonitorService processMonitorService,
    ISystemMonitorService systemMonitorService,
    IStartupAnalyzerService startupAnalyzerService) : IScanService
{
    private const int ProcessListLimit = 20;

    public async Task<ScanResult> ScanAsync(
        bool includeStartupApplications,
        IReadOnlyList<StartupApp> currentStartupApplications,
        CancellationToken cancellationToken)
    {
        Task<ProcessCollectionSnapshot> processTask =
            processMonitorService.SampleAsync(cancellationToken);
        Task<IReadOnlyList<StartupApp>> startupTask = includeStartupApplications
            ? startupAnalyzerService.AnalyzeAsync(cancellationToken)
            : Task.FromResult(currentStartupApplications);

        await Task.WhenAll(processTask, startupTask).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        ProcessCollectionSnapshot processSnapshot = await processTask.ConfigureAwait(false);
        IReadOnlyList<ProcessInfo> processes = processSnapshot.Processes;
        SystemSnapshot systemSnapshot = systemMonitorService.Sample(processSnapshot.ObservedProcessCount);

        ProcessInfo[] topCpu = processes
            .OrderByDescending(process => process.CpuUsagePercent)
            .ThenBy(process => process.Name, StringComparer.OrdinalIgnoreCase)
            .Take(ProcessListLimit)
            .ToArray();
        ProcessInfo[] topMemory = processes
            .OrderByDescending(process => process.WorkingSetBytes)
            .ThenBy(process => process.Name, StringComparer.OrdinalIgnoreCase)
            .Take(ProcessListLimit)
            .ToArray();
        int potentialImpactCount = processes.Count(process =>
            process.Recommendation == ProcessRecommendation.PotentialGamingImpact);

        return new ScanResult(
            systemSnapshot,
            processes,
            topCpu,
            topMemory,
            await startupTask.ConfigureAwait(false),
            potentialImpactCount);
    }
}
