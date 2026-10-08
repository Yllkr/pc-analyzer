using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PCAnalyzer.Benchmarking;

public sealed class BenchmarkHistoryService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _historyPath;

    public BenchmarkHistoryService(string? historyPath = null)
    {
        _historyPath = historyPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PCAnalyzer",
            "benchmark-history.json");
    }

    public IReadOnlyList<BenchmarkRun> Load()
    {
        try
        {
            if (!File.Exists(_historyPath))
            {
                return [];
            }

            return JsonSerializer.Deserialize<List<BenchmarkRun>>(
                File.ReadAllText(_historyPath), JsonOptions) ?? [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    public void Save(BenchmarkRun run)
    {
        List<BenchmarkRun> runs = Load().ToList();
        runs.Add(run);
        runs = runs.OrderByDescending(item => item.CapturedAt).Take(100).ToList();

        string? directory = Path.GetDirectoryName(_historyPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string temporaryPath = _historyPath + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(runs, JsonOptions));
        File.Move(temporaryPath, _historyPath, true);
    }

    public static BenchmarkRun? LatestFor(
        IReadOnlyList<BenchmarkRun> runs,
        string gameExecutable,
        BenchmarkStage stage) =>
        runs
            .Where(run => run.Stage == stage
                && string.Equals(run.GameExecutable, gameExecutable, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(run => run.CapturedAt)
            .FirstOrDefault();
}
