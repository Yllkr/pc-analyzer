namespace PCAnalyzer.Benchmarking;

public enum BottleneckKind
{
    CpuLimited,
    GpuLimited,
    BothLimited,
    FrameRateCapped,
    Inconclusive
}

/// <summary>
/// Explains which part of the PC limits a capture by comparing PresentMon's per-frame GPU
/// busy time (and CPU busy time when the capture has it) with the frame time. A GPU busy for
/// nearly the whole frame sets the pace; a GPU that clearly waits means the CPU side does.
/// Missing columns give no verdict rather than a guess.
/// </summary>
public sealed record BottleneckAnalysis(
    BottleneckKind Kind,
    double? CpuBusyShare,
    double GpuBusyShare,
    double? CpuOnlyFps,
    double GpuOnlyFps,
    double AverageFps)
{
    /// <summary>GPU busy for at least this share of the frame time means GPU-bound.</summary>
    public const double GpuLimitShare = 0.90;

    /// <summary>CPU busy for at least this share of the frame time means CPU-bound.</summary>
    public const double CpuLimitShare = 0.85;

    /// <summary>Without CPU timing, a GPU busy less than this share is clearly waiting on the CPU side.</summary>
    public const double ClearlyLowerShare = 0.75;

    public static BottleneckAnalysis? From(FrameMetrics metrics)
    {
        double frameMs = metrics.AverageCpuFrameTimeMs ?? metrics.AverageFrametimeMs;
        if (metrics.AverageGpuBusyMs is not { } gpuBusy || gpuBusy <= 0 || frameMs <= 0)
        {
            return null;
        }

        double gpuShare = Math.Min(1, gpuBusy / frameMs);
        double? cpuBusy = metrics.AverageCpuBusyMs is > 0 ? metrics.AverageCpuBusyMs : null;
        double? cpuShare = cpuBusy is { } cpu ? Math.Min(1, cpu / frameMs) : null;
        bool gpuLimited = gpuShare >= GpuLimitShare;

        BottleneckKind kind = cpuShare switch
        {
            { } share => (share >= CpuLimitShare, gpuLimited) switch
            {
                (true, true) => BottleneckKind.BothLimited,
                (false, true) => BottleneckKind.GpuLimited,
                (true, false) => BottleneckKind.CpuLimited,
                _ => BottleneckKind.FrameRateCapped
            },
            null when gpuLimited => BottleneckKind.GpuLimited,
            null when gpuShare < ClearlyLowerShare => BottleneckKind.CpuLimited,
            _ => BottleneckKind.Inconclusive
        };

        return new BottleneckAnalysis(kind, cpuShare, gpuShare, 1000 / cpuBusy, 1000 / gpuBusy, metrics.AverageFps);
    }

    public bool HasCpuData => CpuBusyShare is not null;

    public string CpuBusyDisplay => CpuBusyShare is { } share ? $"{share:P0}" : "n/a";
    public string GpuBusyDisplay => $"{GpuBusyShare:P0}";
    public double CpuBusyPercent => (CpuBusyShare ?? 0) * 100;
    public double GpuBusyPercent => GpuBusyShare * 100;

    public string Title => Kind switch
    {
        BottleneckKind.CpuLimited => "CPU-limited",
        BottleneckKind.GpuLimited => "GPU-limited",
        BottleneckKind.BothLimited => "CPU and GPU both near their limit",
        BottleneckKind.FrameRateCapped => "Frame rate is capped",
        _ => "Not enough data for a clear verdict"
    };

    public string Summary => Kind switch
    {
        BottleneckKind.CpuLimited when !HasCpuData =>
            $"The GPU is busy only {GpuBusyShare:P0} of each frame, so it waits on the CPU side. " +
            "This capture has no CPU busy column, so a frame cap (V-Sync or an FPS limit) could also explain it.",
        BottleneckKind.CpuLimited =>
            $"The CPU is busy {CpuBusyShare:P0} of every frame while the GPU waits {1 - GpuBusyShare:P0} of it. " +
            $"The GPU alone could render about {GpuOnlyFps:F0} FPS, but the CPU holds you near {CpuOnlyFps:F0}.",
        BottleneckKind.GpuLimited =>
            $"The GPU is busy {GpuBusyShare:P0} of every frame, so it sets your frame rate" +
            (CpuOnlyFps is { } cpuFps ? $". The CPU could prepare about {cpuFps:F0} FPS, but the GPU finishes about {GpuOnlyFps:F0}." : "."),
        BottleneckKind.BothLimited =>
            $"The CPU ({CpuBusyShare:P0}) and GPU ({GpuBusyShare:P0}) are both busy almost the whole frame. " +
            "Lowering only one side's load will gain little.",
        BottleneckKind.FrameRateCapped =>
            $"Neither the CPU ({CpuBusyShare:P0}) nor the GPU ({GpuBusyShare:P0}) is busy for the whole frame, " +
            $"so something else limits you to {AverageFps:F0} FPS: usually V-Sync, an in-game FPS cap, or your monitor's refresh rate.",
        _ =>
            $"The GPU is busy {GpuBusyShare:P0} of each frame: not clearly the limit, not clearly waiting. " +
            "The capture has no CPU busy column, so PC Analyzer will not guess. A newer PresentMon reports it."
    };

    public IReadOnlyList<string> Tips => Kind switch
    {
        BottleneckKind.CpuLimited =>
        [
            "Lower CPU-heavy settings first: ray tracing, crowd or population density, view distance, and physics.",
            "Frame generation (DLSS 3 / FSR 3) helps most here because it adds frames without extra CPU work.",
            "Upscaling (DLSS / FSR / XeSS) and lower resolution or textures will barely raise FPS.",
            "You can raise resolution, textures, or anti-aliasing almost for free.",
            "Close background apps or use Game Boost; they compete with the game for CPU time.",
            "Check RAM speed in the Tweaks tab health check: RAM below its rated speed (XMP/EXPO off) costs CPU-bound FPS."
        ],
        BottleneckKind.GpuLimited =>
        [
            "Turn on upscaling (DLSS / FSR / XeSS) or lower the render resolution — the biggest single gain.",
            "Lower GPU-heavy settings: ray tracing, shadows, volumetric fog and lighting, and anti-aliasing.",
            "CPU-side settings such as crowd density or view distance will change little.",
            "The power profile in this app mainly affects the CPU, so expect small gains from it."
        ],
        BottleneckKind.BothLimited =>
        [
            "Ray tracing loads both CPU and GPU — lowering it is the most effective single change.",
            "Combine upscaling (for the GPU) with frame generation (for the CPU side).",
            "Expect modest gains from any single setting; change one at a time and recapture."
        ],
        BottleneckKind.Inconclusive =>
        [
            "Capture again with a current PresentMon build that records CPUBusy.",
            "Meanwhile, test one change: lower the resolution. If FPS rises, the GPU was the limit; if not, it was the CPU."
        ],
        _ =>
        [
            "If you want more FPS, raise or remove the in-game frame cap and turn off V-Sync (use G-Sync / FreeSync if available).",
            "If the cap matches your monitor's refresh rate, you already get every frame it can show.",
            "There is headroom: you can raise graphics quality without losing FPS."
        ]
    };
}
