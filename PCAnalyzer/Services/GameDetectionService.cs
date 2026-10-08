using PCAnalyzer.Models;

namespace PCAnalyzer.Services;

public sealed class GameDetectionService : IGameDetectionService
{
    public GameProcessInfo? DetectActiveGame(IReadOnlyList<ProcessInfo> processes)
    {
        ProcessInfo? game = processes
            .Where(process => process.Category == ProcessCategory.Game)
            .OrderByDescending(process => process.CpuUsagePercent)
            .ThenByDescending(process => process.WorkingSetBytes)
            .FirstOrDefault();

        return game is null
            ? null
            : new GameProcessInfo(game.Id, game.Name, game.CpuUsagePercent, game.WorkingSetBytes);
    }
}
