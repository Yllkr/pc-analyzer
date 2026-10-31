namespace PCAnalyzer.Benchmarking;

public enum BottleneckKind
{
    CpuLimited,
    GpuLimited,
    BothLimited,
    FrameRateCapped
}

/// <summary>
/// Explains which part of the PC limits a capture, from PresentMon's per-frame CPU and GPU
/// busy times. A part that is busy for nearly the whole frame is the limit; the other one
/// waits. When neither is close, something outside both (V-Sync, an FPS cap) sets the pace.
/// </summary>
public sealed record BottleneckAnalysis(
    BottleneckKind Kind,
    double CpuBusyShare,
    double GpuBusyShare,
    double CpuOnlyFps,
    double GpuOnlyFps,
    double AverageFps)
{
    /// <summary>Busy for at least this share of the frame means that part sets the frame rate.</summary>
    public const double LimitShare = 0.85;

    public static BottleneckAnalysis? From(FrameMetrics metrics)
    {
        double frameMs = metrics.AverageCpuFrameTimeMs ?? metrics.AverageFrametimeMs;
        if (metrics.AverageCpuBusyMs is not { } cpuBusy
            || metrics.AverageGpuBusyMs is not { } gpuBusy
            || cpuBusy <= 0
            || gpuBusy <= 0
            || frameMs <= 0)
        {
            return null;
        }

        double cpuShare = Math.Min(1, cpuBusy / frameMs);
        double gpuShare = Math.Min(1, gpuBusy / frameMs);
        BottleneckKind kind = (cpuShare >= LimitShare, gpuShare >= LimitShare) switch
        {
            (true, true) => BottleneckKind.BothLimited,
            (false, true) => BottleneckKind.GpuLimited,
            (true, false) => BottleneckKind.CpuLimited,
            _ => BottleneckKind.FrameRateCapped
        };

        return new BottleneckAnalysis(kind, cpuShare, gpuShare, 1000 / cpuBusy, 1000 / gpuBusy, metrics.AverageFps);
    }

    public string CpuBusyDisplay => $"{CpuBusyShare:P0}";
    public string GpuBusyDisplay => $"{GpuBusyShare:P0}";
    public double CpuBusyPercent => CpuBusyShare * 100;
    public double GpuBusyPercent => GpuBusyShare * 100;

    public string Title => Kind switch
    {
        BottleneckKind.CpuLimited => "CPU-limited",
        BottleneckKind.GpuLimited => "GPU-limited",
        BottleneckKind.BothLimited => "CPU and GPU both near their limit",
        _ => "Frame rate is capped"
    };

    public string Summary => Kind switch
    {
        BottleneckKind.CpuLimited =>
            $"The CPU is busy {CpuBusyShare:P0} of every frame while the GPU waits {1 - GpuBusyShare:P0} of it. " +
            $"The GPU alone could render about {GpuOnlyFps:F0} FPS, but the CPU holds you near {CpuOnlyFps:F0}.",
        BottleneckKind.GpuLimited =>
            $"The GPU is busy {GpuBusyShare:P0} of every frame, so it sets your frame rate. " +
            $"The CPU could prepare about {CpuOnlyFps:F0} FPS, but the GPU finishes about {GpuOnlyFps:F0}.",
        BottleneckKind.BothLimited =>
            $"The CPU ({CpuBusyShare:P0}) and GPU ({GpuBusyShare:P0}) are both busy almost the whole frame. " +
            "Lowering only one side's load will gain little.",
        _ =>
            $"Neither the CPU ({CpuBusyShare:P0}) nor the GPU ({GpuBusyShare:P0}) is busy for the whole frame, " +
            $"so something else limits you to {AverageFps:F0} FPS: usually V-Sync, an in-game FPS cap, or your monitor's refresh rate."
    };

    public IReadOnlyList<string> Tips => Kind switch
    {
        BottleneckKind.CpuLimited =>
        [
            "Lower CPU-heavy settings first: ray tracing, crowd or population density, view distance, and physics.",
            "Frame generation (DLSS 3 / FSR 3) helps most here because it adds frames without extra CPU work.",
            "Upscaling (DLSS / FSR / XeSS) and lower resolution or textures will barely raise FPS.",
            "You can raise resolution, textures, or anti-aliasing almost for free.",
            "Close heavy background apps; they compete with the game for CPU time."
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
        _ =>
        [
            "If you want more FPS, raise or remove the in-game frame cap and turn off V-Sync (use G-Sync / FreeSync if available).",
            "If the cap matches your monitor's refresh rate, you already get every frame it can show.",
            "There is headroom: you can raise graphics quality without losing FPS."
        ]
    };
}
