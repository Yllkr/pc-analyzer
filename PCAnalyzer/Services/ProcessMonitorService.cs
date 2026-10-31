using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using PCAnalyzer.Models;

namespace PCAnalyzer.Services;

public sealed class ProcessMonitorService(IProcessClassificationService classificationService)
    : IProcessMonitorService
{
    private const int PrimingDelayMilliseconds = 700;
    private const uint ProcessQueryLimitedInformation = 0x1000;

    private readonly Dictionary<int, TimeSpan> _previousCpuTimes = [];
    private readonly Dictionary<int, (string Name, string? Path)> _pathCache = [];
    private readonly SemaphoreSlim _sampleGate = new(1, 1);
    private long _previousTimestamp;

    public async Task<ProcessCollectionSnapshot> SampleAsync(CancellationToken cancellationToken)
    {
        await _sampleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_previousTimestamp == 0)
            {
                // CPU usage is a delta between two samples. Without a baseline the first
                // scan would report 0% for every process, so take one and wait briefly.
                await Task.Run(() => SampleCore(cancellationToken), cancellationToken).ConfigureAwait(false);
                await Task.Delay(PrimingDelayMilliseconds, cancellationToken).ConfigureAwait(false);
            }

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
                    string? executablePath = GetCachedExecutablePath(id, name);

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
        var liveIds = results.Select(process => process.Id).ToHashSet();
        foreach (int exitedId in _pathCache.Keys.Where(processId => !liveIds.Contains(processId)).ToArray())
        {
            _pathCache.Remove(exitedId);
        }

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

    private string? GetCachedExecutablePath(int processId, string name)
    {
        if (_pathCache.TryGetValue(processId, out (string Name, string? Path) cached)
            && string.Equals(cached.Name, name, StringComparison.Ordinal))
        {
            return cached.Path;
        }

        string? path = TryGetExecutablePath(processId);
        _pathCache[processId] = (name, path);
        return path;
    }

    /// <summary>
    /// Reads the image path with limited-query rights, which works for elevated and
    /// 32-bit processes where Process.MainModule throws, and is far cheaper.
    /// </summary>
    private static string? TryGetExecutablePath(int processId)
    {
        IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var buffer = new StringBuilder(1024);
            int size = buffer.Capacity;
            return QueryFullProcessImageName(handle, 0, buffer, ref size) ? buffer.ToString(0, size) : null;
        }
        finally
        {
            CloseHandle(handle);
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

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder exeName, ref int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
