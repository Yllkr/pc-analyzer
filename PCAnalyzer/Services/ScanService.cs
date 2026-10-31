using PCAnalyzer.Models;

namespace PCAnalyzer.Services;

public sealed class ScanService(
    IProcessMonitorService processMonitorService,
    ISystemMonitorService systemMonitorService) : IScanService
{
    private const int ProcessListLimit = 20;

    public async Task<ScanResult> ScanAsync(CancellationToken cancellationToken)
    {
        ProcessCollectionSnapshot processSnapshot = await processMonitorService
            .SampleAsync(cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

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
            potentialImpactCount);
    }
}
