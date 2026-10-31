using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using PCAnalyzer.Services;

namespace PCAnalyzer.Benchmarking;

/// <summary>One reading taken during a capture. Null fields are ones Windows did not expose.</summary>
public sealed record ThermalSample(
    double? CpuPerformancePercent,
    double? CpuPerformanceLimitPercent,
    double? ThermalZoneCelsius,
    double? PassiveLimitPercent,
    double? GpuCelsius,
    double? GpuClockMhz,
    bool? GpuThermalSlowdown);

public enum ThermalStatus
{
    NotLimited,
    PossiblyLimited,
    Unavailable
}

public sealed record ThermalAssessment(ThermalStatus Status, string Detail)
{
    public string Title => Status switch
    {
        ThermalStatus.PossiblyLimited => "Possibly thermal-limited",
        ThermalStatus.NotLimited => "No throttling detected",
        _ => "Thermal data unavailable"
    };

    public string Display => $"{Title}: {Detail}";

    /// <summary>A clock that falls by more than this share between the first and last third of a run is flagged.</summary>
    public const double ClockDropShare = 0.15;

    /// <summary>Windows reports CPU performance limited below this percentage (thermal or power).</summary>
    public const double PerformanceLimitThreshold = 95;

    /// <summary>
    /// Decides whether a run may have been slowed by heat. It only says "possibly": a dropping
    /// clock can also mean the load fell. Without any readings it never guesses.
    /// </summary>
    public static ThermalAssessment Evaluate(IReadOnlyList<ThermalSample> samples)
    {
        bool hasCpu = samples.Any(sample => sample.CpuPerformancePercent is not null || sample.CpuPerformanceLimitPercent is not null);
        bool hasGpu = samples.Any(sample => sample.GpuClockMhz is not null || sample.GpuThermalSlowdown is not null);
        bool hasZones = samples.Any(sample => sample.PassiveLimitPercent is not null || sample.ThermalZoneCelsius is not null);
        if (samples.Count < 3 || (!hasCpu && !hasGpu && !hasZones))
        {
            return new ThermalAssessment(ThermalStatus.Unavailable, "Windows did not expose CPU or GPU clock or temperature data during this capture.");
        }

        var reasons = new List<string>();
        if (samples.Count(sample => sample.GpuThermalSlowdown == true) >= 2)
        {
            reasons.Add("the GPU driver reported thermal slowdown");
        }

        if (samples.Count(sample => sample.PassiveLimitPercent is < 100) >= 2)
        {
            reasons.Add("Windows applied passive cooling limits");
        }

        double[] limits = samples.Select(sample => sample.CpuPerformanceLimitPercent).OfType<double>().ToArray();
        if (limits.Length >= 3 && limits.Average() < PerformanceLimitThreshold)
        {
            reasons.Add($"the CPU was held to {limits.Average():F0}% of its performance by a thermal or power limit");
        }

        if (ClockDrop(samples.Select(sample => sample.CpuPerformancePercent).ToArray()) is { } cpuDrop and > ClockDropShare)
        {
            reasons.Add($"CPU clock fell {cpuDrop:P0} during the run");
        }

        if (ClockDrop(samples.Select(sample => sample.GpuClockMhz).ToArray()) is { } gpuDrop and > ClockDropShare)
        {
            reasons.Add($"GPU clock fell {gpuDrop:P0} during the run");
        }

        double? peakGpu = samples.Select(sample => sample.GpuCelsius).OfType<double>().DefaultIfEmpty().Max() is > 0 and var peak ? peak : null;
        string temperature = peakGpu is { } gpuTemp ? $" Peak GPU temperature {gpuTemp:F0} °C." : string.Empty;

        return reasons.Count > 0
            ? new ThermalAssessment(ThermalStatus.PossiblyLimited,
                $"{char.ToUpperInvariant(reasons[0][0])}{string.Join("; ", reasons)[1..]}. Don't credit or blame a tweak for this run; let the PC cool and capture again.{temperature}")
            : new ThermalAssessment(ThermalStatus.NotLimited, $"Clocks stayed steady{(hasGpu ? " and the GPU reported no thermal slowdown" : string.Empty)}.{temperature}");
    }

    /// <summary>Relative fall from the first third to the last third of the run, or null without enough readings.</summary>
    private static double? ClockDrop(IReadOnlyList<double?> values)
    {
        double[] known = values.OfType<double>().Where(value => value > 0).ToArray();
        if (known.Length < 6)
        {
            return null;
        }

        int third = known.Length / 3;
        double start = known.Take(third).Average();
        double end = known.TakeLast(third).Average();
        return start <= 0 ? null : (start - end) / start;
    }
}

/// <summary>
/// Samples CPU performance counters and, on NVIDIA GPUs, nvidia-smi once per second while a
/// capture runs. Every source is optional; missing ones simply stay null.
/// </summary>
public sealed class ThermalMonitor
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    public async Task<ThermalAssessment> MonitorAsync(Task capture, CancellationToken cancellationToken)
    {
        var samples = new List<ThermalSample>();
        using PdhQuery? counters = PdhQuery.TryOpen(
        [
            @"\Processor Information(_Total)\% Processor Performance",
            @"\Processor Information(_Total)\% Performance Limit",
            @"\Thermal Zone Information(*)\Temperature",
            @"\Thermal Zone Information(*)\% Passive Limit"
        ]);
        using var gpu = NvidiaSmiReader.TryStart();

        while (!capture.IsCompleted && !cancellationToken.IsCancellationRequested)
        {
            await Task.WhenAny(capture, Task.Delay(Interval, CancellationToken.None)).ConfigureAwait(false);
            double?[] cpu = Sample(counters);
            (double? gpuTemp, double? gpuClock, bool? slowdown) = gpu?.Latest ?? (null, null, null);
            // Thermal zones report Kelvin.
            double? zone = cpu[2] is { } kelvin ? kelvin - 273.15 : null;
            samples.Add(new ThermalSample(cpu[0], cpu[1], zone, cpu[3], gpuTemp, gpuClock, slowdown));
        }

        return ThermalAssessment.Evaluate(samples);
    }

    /// <summary>Thermal zones and limits keep the hottest / most limited instance.</summary>
    private static double?[] Sample(PdhQuery? counters)
    {
        var values = new double?[4];
        if (counters is null || !counters.Collect())
        {
            return values;
        }

        for (int index = 0; index < values.Length; index++)
        {
            double[] readings = counters.Read(index).Select(reading => reading.Value).ToArray();
            bool isLimit = index is 1 or 3;
            values[index] = readings.Length == 0 ? null : isLimit ? readings.Min() : readings.Max();
        }

        return values;
    }

    /// <summary>Streams temperature, SM clock, and thermal-slowdown flags from nvidia-smi when it is installed.</summary>
    private sealed class NvidiaSmiReader : IDisposable
    {
        private readonly Process _process;

        private NvidiaSmiReader(Process process)
        {
            _process = process;
            _process.OutputDataReceived += (_, e) => Parse(e.Data);
            _process.BeginOutputReadLine();
        }

        public (double? Temperature, double? ClockMhz, bool? ThermalSlowdown) Latest { get; private set; }

        public static NvidiaSmiReader? TryStart()
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "nvidia-smi.exe");
            if (!File.Exists(path))
            {
                return null;
            }

            var startInfo = new ProcessStartInfo(path)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            startInfo.ArgumentList.Add("--query-gpu=temperature.gpu,clocks.sm,clocks_event_reasons.hw_thermal_slowdown,clocks_event_reasons.sw_thermal_slowdown");
            startInfo.ArgumentList.Add("--format=csv,noheader,nounits");
            startInfo.ArgumentList.Add("-lms");
            startInfo.ArgumentList.Add("1000");
            try
            {
                Process? process = Process.Start(startInfo);
                return process is null ? null : new NvidiaSmiReader(process);
            }
            catch (Win32Exception)
            {
                return null;
            }
        }

        private void Parse(string? line)
        {
            string[] fields = line?.Split(',', StringSplitOptions.TrimEntries) ?? [];
            if (fields.Length < 4)
            {
                return;
            }

            double? Number(string text) =>
                double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ? value : null;
            bool? Active(string text) => text.Equals("Active", StringComparison.OrdinalIgnoreCase) ? true
                : text.Equals("Not Active", StringComparison.OrdinalIgnoreCase) ? false
                : null;
            bool? hardware = Active(fields[2]);
            bool? software = Active(fields[3]);
            Latest = (Number(fields[0]), Number(fields[1]), hardware is null && software is null ? null : hardware == true || software == true);
        }

        public void Dispose()
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill();
                }
            }
            catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
            {
            }

            _process.Dispose();
        }
    }
}
