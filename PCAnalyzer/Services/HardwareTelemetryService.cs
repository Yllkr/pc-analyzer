using System.Diagnostics;
using LibreHardwareMonitor.Hardware;
using PCAnalyzer.Models;

namespace PCAnalyzer.Services;

/// <summary>Live system and game counters. A null value means Windows or the hardware did not report it.</summary>
public sealed record LiveTelemetry(
    double? CpuPercent,
    double? GpuPercent,
    double? CpuTempCelsius,
    double? GpuTempCelsius,
    ulong? RamUsedBytes,
    ulong? RamTotalBytes,
    long? GameRamBytes,
    long? GameVramBytes);

/// <summary>
/// Samples CPU, GPU, temperature, and memory counters every 500 ms on a background thread.
/// GPU usage comes from the Windows "GPU Engine" counters (the same as Task Manager);
/// temperatures come from LibreHardwareMonitor, which reads GPUs through the vendor driver
/// and CPUs only when its signed PawnIO driver is installed. Nothing is injected anywhere.
/// </summary>
public sealed class HardwareTelemetryService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(500);

    public Task RunAsync(Func<int?> processId, Action<LiveTelemetry> onSample, CancellationToken cancellationToken) =>
        Task.Factory.StartNew(
            () => Run(processId, onSample, cancellationToken),
            cancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

    private static void Run(Func<int?> processId, Action<LiveTelemetry> onSample, CancellationToken cancellationToken)
    {
        var system = new SystemMonitorService();
        var vram = new GpuMemoryProbe();
        using PdhQuery? gpuEngines = PdhQuery.TryOpen([@"\GPU Engine(*)\Utilization Percentage"]);
        using var temperatures = TemperatureReader.TryOpen();

        while (!cancellationToken.IsCancellationRequested)
        {
            long started = Stopwatch.GetTimestamp();
            SystemSnapshot snapshot = system.Sample(0);
            int? pid = processId();
            long? gameRam = null;
            long? gameVram = null;
            if (pid is { } id)
            {
                try
                {
                    using Process game = Process.GetProcessById(id);
                    gameRam = game.WorkingSet64;
                }
                catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
                {
                }

                gameVram = vram.ReadProcessDedicatedBytes(id);
            }

            (double? cpuTemp, double? gpuTemp, double? gpuLoad) = temperatures?.Read() ?? (null, null, null);
            onSample(new LiveTelemetry(
                snapshot.TotalMemoryBytes == 0 ? null : snapshot.CpuUsagePercent,
                ReadGpuUsage(gpuEngines) ?? gpuLoad,
                cpuTemp,
                gpuTemp,
                snapshot.TotalMemoryBytes == 0 ? null : snapshot.UsedMemoryBytes,
                snapshot.TotalMemoryBytes == 0 ? null : snapshot.TotalMemoryBytes,
                gameRam,
                gameVram));

            TimeSpan remaining = Interval - Stopwatch.GetElapsedTime(started);
            if (remaining > TimeSpan.Zero)
            {
                cancellationToken.WaitHandle.WaitOne(remaining);
            }
        }
    }

    /// <summary>Task Manager's GPU %: per engine, sum every process's share, then take the busiest engine.</summary>
    public static double? GpuUsageFromEngines(IEnumerable<(string Instance, double Value)> readings)
    {
        double? busiest = null;
        foreach (IGrouping<string, (string Instance, double Value)> engine in readings
                     .Where(reading => reading.Instance.Contains("_eng_", StringComparison.Ordinal))
                     .GroupBy(reading => EngineKey(reading.Instance)))
        {
            double total = engine.Sum(reading => reading.Value);
            busiest = Math.Max(busiest ?? 0, total);
        }

        return busiest is { } value ? Math.Min(100, value) : null;
    }

    private static string EngineKey(string instance)
    {
        int luid = instance.IndexOf("luid_", StringComparison.Ordinal);
        return luid >= 0 ? instance[luid..] : instance;
    }

    private static double? ReadGpuUsage(PdhQuery? engines) =>
        engines is not null && engines.Has(0) && engines.Collect() ? GpuUsageFromEngines(engines.Read(0)) : null;

    /// <summary>CPU and GPU temperatures (and GPU load as a fallback) through LibreHardwareMonitor.</summary>
    private sealed class TemperatureReader : IDisposable
    {
        private readonly Computer _computer;

        private TemperatureReader(Computer computer) => _computer = computer;

        public static TemperatureReader? TryOpen()
        {
            try
            {
                var computer = new Computer { IsCpuEnabled = true, IsGpuEnabled = true };
                computer.Open();
                return new TemperatureReader(computer);
            }
            catch (Exception)
            {
                // Hardware libraries can fail in many vendor-specific ways; temperatures then show N/A.
                return null;
            }
        }

        public (double? CpuTemp, double? GpuTemp, double? GpuLoad) Read()
        {
            double? cpuTemp = null, gpuTemp = null, gpuLoad = null;
            int gpuRank = int.MaxValue;
            try
            {
                foreach (IHardware hardware in _computer.Hardware)
                {
                    hardware.Update();
                    if (hardware.HardwareType == HardwareType.Cpu)
                    {
                        cpuTemp ??= Pick(hardware, SensorType.Temperature, "Package", "Tctl", "Tdie", "Core");
                        continue;
                    }

                    // Prefer the discrete GPU the game is most likely using.
                    int rank = hardware.HardwareType switch
                    {
                        HardwareType.GpuNvidia => 0,
                        HardwareType.GpuAmd => 1,
                        HardwareType.GpuIntel => 2,
                        _ => int.MaxValue
                    };
                    if (rank < gpuRank && Pick(hardware, SensorType.Temperature, "GPU Core", "Core", "Hot Spot") is { } temp)
                    {
                        gpuRank = rank;
                        gpuTemp = temp;
                        gpuLoad = Pick(hardware, SensorType.Load, "GPU Core", "D3D 3D", "Core");
                    }
                }
            }
            catch (Exception)
            {
                return (null, null, null);
            }

            return (cpuTemp, gpuTemp, gpuLoad);
        }

        private static double? Pick(IHardware hardware, SensorType type, params string[] preferredNames)
        {
            ISensor[] sensors = hardware.Sensors.Where(sensor => sensor.SensorType == type && sensor.Value is > 0).ToArray();
            foreach (string name in preferredNames)
            {
                if (sensors.FirstOrDefault(sensor => sensor.Name.Contains(name, StringComparison.OrdinalIgnoreCase)) is { } match)
                {
                    return match.Value;
                }
            }

            return null;
        }

        public void Dispose()
        {
            try
            {
                _computer.Close();
            }
            catch (Exception)
            {
            }
        }
    }
}
