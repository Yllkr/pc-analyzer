using System.Diagnostics;
using PCAnalyzer.Models;

namespace PCAnalyzer.Services;

public sealed class ProcessMonitorService(IProcessClassificationService classificationService)
    : IProcessMonitorService
{
    private readonly Dictionary<int, TimeSpan> _previousCpuTimes = [];
    private readonly SemaphoreSlim _sampleGate = new(1, 1);
    private long _previousTimestamp;

    public async Task<ProcessCollectionSnapshot> SampleAsync(CancellationToken cancellationToken)
    {
        await _sampleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(
                () => SampleCore(cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sampleGate.Release();
        }
    }

    private ProcessCollectionSnapshot SampleCore(CancellationToken cancellationToken)
    {
        long timestamp = Stopwatch.GetTimestamp();
        double elapsedSeconds = _previousTimestamp == 0
            ? 0
            : (timestamp - _previousTimestamp) / (double)Stopwatch.Frequency;

        var currentCpuTimes = new Dictionary<int, TimeSpan>();
        var results = new List<ProcessInfo>();

        Process[] observedProcesses = Process.GetProcesses();
        try
        {
            foreach (Process process in observedProcesses)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    int id = process.Id;
                    string name = process.ProcessName;
                    TimeSpan? totalCpuTime = TryGetCpuTime(process);
                    long workingSet = TryGetWorkingSet(process);
                    string? executablePath = TryGetExecutablePath(process);

                    double cpuUsage = totalCpuTime.HasValue
                        ? CalculateCpuUsage(id, totalCpuTime.Value, elapsedSeconds)
                        : 0;
                    ProcessClassification classification = classificationService.Classify(name, executablePath);

                    if (totalCpuTime.HasValue)
                    {
                        currentCpuTimes[id] = totalCpuTime.Value;
                    }

                    results.Add(new ProcessInfo(
                        id,
                        name,
                        cpuUsage,
                        workingSet,
                        classification.Category,
                        classification.Recommendation,
                        classification.Reason,
                        classification.IsProtected));
                }
                catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    // Processes can exit or become inaccessible while the snapshot is being collected.
                }
            }
        }
        finally
        {
            foreach (Process process in observedProcesses)
            {
                process.Dispose();
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        _previousTimestamp = timestamp;
        _previousCpuTimes.Clear();
        foreach ((int processId, TimeSpan cpuTime) in currentCpuTimes)
        {
            _previousCpuTimes[processId] = cpuTime;
        }

        return new ProcessCollectionSnapshot(observedProcesses.Length, results);
    }

    private double CalculateCpuUsage(int processId, TimeSpan totalCpuTime, double elapsedSeconds)
    {
        if (elapsedSeconds <= 0 || !_previousCpuTimes.TryGetValue(processId, out TimeSpan previousCpuTime))
        {
            return 0;
        }

        double cpuSeconds = (totalCpuTime - previousCpuTime).TotalSeconds;
        if (cpuSeconds < 0)
        {
            return 0;
        }

        return Math.Clamp(
            cpuSeconds / elapsedSeconds / Environment.ProcessorCount * 100d,
            0,
            100);
    }

    private static string? TryGetExecutablePath(Process process)
    {
        try
        {
            return process.MainModule?.FileName;
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    private static TimeSpan? TryGetCpuTime(Process process)
    {
        try
        {
            return process.TotalProcessorTime;
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    private static long TryGetWorkingSet(Process process)
    {
        try
        {
            return process.WorkingSet64;
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return 0;
        }
    }
}
