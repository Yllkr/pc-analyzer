using PCAnalyzer.Models;

namespace PCAnalyzer.Benchmarking;

public enum BenchmarkStage
{
    Before,
    After
}

public sealed record FrameMetrics(
    int FrameCount,
    double AverageFps,
    double OnePercentLowFps,
    double AverageFrametimeMs,
    double P99FrametimeMs,
    double MeasuredSeconds,
    string FrameBasis,
    double? AverageGpuBusyMs = null,
    double? AverageCpuBusyMs = null,
    double? AverageCpuFrameTimeMs = null)
{
    public string AverageFpsDisplay => $"{AverageFps:F1} FPS";
    public string OnePercentLowDisplay => $"{OnePercentLowFps:F1} FPS";
    public string P99Display => $"{P99FrametimeMs:F2} ms";
    public string FrameCountDisplay => $"{FrameCount:N0} frames";
}

public sealed record BenchmarkRun(
    BenchmarkStage Stage,
    string GameExecutable,
    int ProcessId,
    DateTimeOffset CapturedAt,
    int RequestedSeconds,
    PerformanceMode AppliedProfile,
    FrameMetrics Metrics,
    string CsvPath,
    ThermalAssessment? Thermal = null)
{
    public string CapturedAtDisplay => CapturedAt.ToLocalTime().ToString("g");
    public string ProfileDisplay => PerformanceModeCatalog.Get(AppliedProfile).DisplayName;
}

/// <summary>Several captures of one stage, summarized so run-to-run noise is visible.</summary>
public sealed record BenchmarkRunSet(IReadOnlyList<BenchmarkRun> Runs)
{
    public BenchmarkRun Latest => Runs.MaxBy(run => run.CapturedAt)!;
    public int Count => Runs.Count;
    public double AverageFps => Runs.Average(run => run.Metrics.AverageFps);
    public double OnePercentLowFps => Runs.Average(run => run.Metrics.OnePercentLowFps);
    public double P99FrametimeMs => Runs.Average(run => run.Metrics.P99FrametimeMs);
    public double FpsSpread => Runs.Max(run => run.Metrics.AverageFps) - Runs.Min(run => run.Metrics.AverageFps);
    public string FrameBasis => Latest.Metrics.FrameBasis;

    public string AverageFpsDisplay => $"{AverageFps:F1} FPS";
    public string OnePercentLowDisplay => $"{OnePercentLowFps:F1} FPS";
    public string P99Display => $"{P99FrametimeMs:F2} ms";
    public string RunCountDisplay => Count == 1
        ? "1 run"
        : $"{Count} runs · {Runs.Min(run => run.Metrics.AverageFps):F0}–{Runs.Max(run => run.Metrics.AverageFps):F0} FPS range";
    public string ProfileDisplay => string.Join(", ", Runs.Select(run => run.ProfileDisplay).Distinct());
    public string CapturedAtDisplay => $"Latest {Latest.CapturedAtDisplay}";

    public bool PossiblyThermalLimited => Runs.Any(run => run.Thermal?.Status == ThermalStatus.PossiblyLimited);

    /// <summary>The worst thermal finding across the runs, so a throttled run is never hidden by a clean one.</summary>
    public string ThermalDisplay =>
        Runs.Where(run => run.Thermal is not null)
            .OrderBy(run => run.Thermal!.Status switch
            {
                ThermalStatus.PossiblyLimited => 0,
                ThermalStatus.NotLimited => 1,
                _ => 2
            })
            .Select(run => run.Thermal!.Status == ThermalStatus.PossiblyLimited
                ? $"{run.Thermal.Title} ({run.CapturedAtDisplay}): {run.Thermal.Detail}"
                : run.Thermal.Title)
            .FirstOrDefault() ?? "Thermal data unavailable (captured before thermal monitoring)";

    public static BenchmarkRunSet? From(IEnumerable<BenchmarkRun> runs)
    {
        BenchmarkRun[] items = runs.ToArray();
        return items.Length == 0 ? null : new BenchmarkRunSet(items);
    }
}

public sealed record BenchmarkComparison(BenchmarkRunSet Before, BenchmarkRunSet After)
{
    /// <summary>GPU work per frame varying more than this between runs means the scene changed.</summary>
    public const double SceneChangeThreshold = 0.20;

    public static BenchmarkComparison? TryCreate(BenchmarkRun? before, BenchmarkRun? after) =>
        before is null || after is null
            ? null
            : TryCreate(new BenchmarkRunSet([before]), new BenchmarkRunSet([after]));

    public static BenchmarkComparison? TryCreate(BenchmarkRunSet? before, BenchmarkRunSet? after)
    {
        if (before is null || after is null)
        {
            return null;
        }

        BenchmarkRun[] all = [.. before.Runs, .. after.Runs];
        bool compatible =
            before.Runs.All(run => run.Stage == BenchmarkStage.Before)
            && after.Runs.All(run => run.Stage == BenchmarkStage.After)
            && all.All(run => string.Equals(run.GameExecutable, all[0].GameExecutable, StringComparison.OrdinalIgnoreCase)
                && run.RequestedSeconds == all[0].RequestedSeconds
                && string.Equals(run.Metrics.FrameBasis, all[0].Metrics.FrameBasis, StringComparison.Ordinal))
            && all.Max(run => run.Metrics.MeasuredSeconds) - all.Min(run => run.Metrics.MeasuredSeconds) <= 3
            && after.Latest.CapturedAt > before.Runs.Min(run => run.CapturedAt);
        return compatible ? new BenchmarkComparison(before, after) : null;
    }

    public double AverageFpsChangePercent => PercentChange(Before.AverageFps, After.AverageFps);

    public double OnePercentLowChangePercent => PercentChange(Before.OnePercentLowFps, After.OnePercentLowFps);

    public double P99FrametimeChangePercent => PercentChange(Before.P99FrametimeMs, After.P99FrametimeMs);

    public string AverageFpsChangeDisplay => $"{AverageFpsChangePercent:+0.0;-0.0;0.0}%";
    public string OnePercentLowChangeDisplay => $"{OnePercentLowChangePercent:+0.0;-0.0;0.0}%";
    public string P99FrametimeChangeDisplay => $"{P99FrametimeChangePercent:+0.0;-0.0;0.0}%";

    /// <summary>
    /// Largest relative difference in GPU work per frame across all runs, or null when a
    /// capture predates GPU tracking. The profiles never change GPU workload, so a large
    /// value means the camera, scene, or graphics settings differed between runs.
    /// </summary>
    public double? GpuWorkVariation
    {
        get
        {
            double[] values = [.. Before.Runs.Concat(After.Runs)
                .Select(run => run.Metrics.AverageGpuBusyMs)
                .OfType<double>()
                .Where(value => value > 0)];
            return values.Length < Before.Count + After.Count
                ? null
                : (values.Max() - values.Min()) / values.Min();
        }
    }

    public bool SceneLikelyChanged => GpuWorkVariation > SceneChangeThreshold;

    /// <summary>Run-to-run noise in FPS, available once each side has at least two runs.</summary>
    public double? NoiseFps => Before.Count >= 2 && After.Count >= 2
        ? Math.Max(Before.FpsSpread, After.FpsSpread)
        : null;

    public BenchmarkVerdict Verdict =>
        SceneLikelyChanged ? BenchmarkVerdict.SceneChanged
        : NoiseFps is not { } noise ? BenchmarkVerdict.NeedsMoreRuns
        : Math.Abs(After.AverageFps - Before.AverageFps) <= noise ? BenchmarkVerdict.WithinNoise
        : BenchmarkVerdict.Measurable;

    public string VerdictTitle => Verdict switch
    {
        BenchmarkVerdict.SceneChanged => "Scene changed — result unreliable",
        BenchmarkVerdict.NeedsMoreRuns => "Indicative only",
        BenchmarkVerdict.WithinNoise => "No clear difference",
        _ => "Consistent difference"
    };

    public string VerdictDetail => Verdict switch
    {
        BenchmarkVerdict.SceneChanged =>
            $"GPU work per frame varied {GpuWorkVariation:P0} between runs. Profiles don't change GPU workload, so the camera, location, or graphics settings differed. Stand still in one spot and recapture.",
        BenchmarkVerdict.NeedsMoreRuns =>
            "Capture at least two runs of each, alternating before and after, so run-to-run noise can be measured.",
        BenchmarkVerdict.WithinNoise =>
            $"The change is smaller than the {NoiseFps:F1} FPS spread between identical runs. Treat it as noise.",
        _ =>
            $"The change is larger than the {NoiseFps:F1} FPS spread between identical runs across {Before.Count + After.Count} captures."
    };

    private static double PercentChange(double before, double after) =>
        before <= 0 ? 0 : (after - before) / before * 100;
}

public enum BenchmarkVerdict
{
    SceneChanged,
    NeedsMoreRuns,
    WithinNoise,
    Measurable
}
