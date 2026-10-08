using PCAnalyzer.Models;

namespace PCAnalyzer.Services;

public interface ISystemMonitorService
{
    SystemSnapshot Sample(int processCount);
}
