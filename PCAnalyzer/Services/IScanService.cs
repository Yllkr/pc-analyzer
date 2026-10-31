using PCAnalyzer.Models;

namespace PCAnalyzer.Services;

public interface IScanService
{
    Task<ScanResult> ScanAsync(CancellationToken cancellationToken);
}
