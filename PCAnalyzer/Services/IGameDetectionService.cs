using PCAnalyzer.Models;

namespace PCAnalyzer.Services;

public interface IGameDetectionService
{
    GameProcessInfo? DetectActiveGame(IReadOnlyList<ProcessInfo> processes);
}
