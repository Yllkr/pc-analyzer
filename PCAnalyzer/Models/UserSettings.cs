using System.Text.Json.Serialization;
using PCAnalyzer.Optimization;

namespace PCAnalyzer.Models;

public sealed class UserSettings
{
    public int SchemaVersion { get; set; } = 2;

    public PerformanceMode SelectedPerformanceMode { get; set; } = PerformanceMode.Balanced;

    public PerformanceMode AppliedPerformanceMode { get; set; } = PerformanceMode.Balanced;

    public bool LiveMetricsEnabled { get; set; }

    public bool InGameOverlayEnabled { get; set; }

    /// <summary>Benchmark runs captured before this moment are excluded from the current comparison.</summary>
    public DateTimeOffset? ComparisonStartedAt { get; set; }

    public List<AppliedOptimizationState> AppliedOptimizationStates { get; set; } = [];

    [JsonPropertyName("ActivePerformanceMode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PerformanceMode? LegacyActivePerformanceMode { get; set; }
}
