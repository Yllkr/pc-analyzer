using PCAnalyzer.Models;

namespace PCAnalyzer.Services;

public interface IProcessMonitorService
{
    Task<ProcessCollectionSnapshot> SampleAsync(CancellationToken cancellationToken);
}
