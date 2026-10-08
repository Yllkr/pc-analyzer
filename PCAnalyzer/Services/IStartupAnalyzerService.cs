using PCAnalyzer.Models;

namespace PCAnalyzer.Services;

public interface IStartupAnalyzerService
{
    Task<IReadOnlyList<StartupApp>> AnalyzeAsync(CancellationToken cancellationToken);
}
