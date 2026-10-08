using PCAnalyzer.Models;

namespace PCAnalyzer.Services;

public interface IScanService
{
    Task<ScanResult> ScanAsync(
        bool includeStartupApplications,
        IReadOnlyList<StartupApp> currentStartupApplications,
        CancellationToken cancellationToken);
}
