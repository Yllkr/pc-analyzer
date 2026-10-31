using System.Text.Json.Serialization;
using PCAnalyzer.Benchmarking;
using PCAnalyzer.Boost;
using PCAnalyzer.Optimization;

namespace PCAnalyzer.Models;

public sealed class UserSettings
{
    public int SchemaVersion { get; set; } = 2;

    public PerformanceMode SelectedPerformanceMode { get; set; } = PerformanceMode.Balanced;

    public PerformanceMode AppliedPerformanceMode { get; set; } = PerformanceMode.Balanced;

    public bool LiveMetricsEnabled { get; set; }

    public bool InGameOverlayEnabled { get; set; }

    public FpsRefreshMode FpsRefreshMode { get; set; } = FpsRefreshMode.Instant;

    public OverlaySettings Overlay { get; set; } = new();

    /// <summary>Benchmark runs captured before this moment are excluded from the current comparison.</summary>
    public DateTimeOffset? ComparisonStartedAt { get; set; }

    public List<AppliedOptimizationState> AppliedOptimizationStates { get; set; } = [];

    /// <summary>A Game Boost that has not been ended yet; restored on the next launch after a crash.</summary>
    public BoostSession? ActiveBoostSession { get; set; }

    /// <summary>Process name of the game that starts a boost automatically, or null.</summary>
    public string? AutoBoostGame { get; set; }

    /// <summary>Checklist keys the user ticked last time.</summary>
    public List<string> BoostSelections { get; set; } = [];

    [JsonPropertyName("ActivePerformanceMode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PerformanceMode? LegacyActivePerformanceMode { get; set; }
}
