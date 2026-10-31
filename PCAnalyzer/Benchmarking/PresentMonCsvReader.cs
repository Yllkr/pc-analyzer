using System.Globalization;
using System.IO;

namespace PCAnalyzer.Benchmarking;

public sealed class PresentMonCsvReader
{
    private const int MinimumFrames = 30;

    public Task<FrameMetrics> ReadAsync(
        string csvPath,
        int expectedProcessId,
        CancellationToken cancellationToken) =>
        Task.Run(() => ReadCore(csvPath, expectedProcessId, cancellationToken), cancellationToken);

    private static FrameMetrics ReadCore(
        string csvPath,
        int expectedProcessId,
        CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(csvPath);
        string? headerLine = reader.ReadLine();
        if (headerLine is null)
        {
            throw new InvalidDataException("PresentMon produced an empty capture.");
        }

        string[] headers = SplitCsvLine(headerLine);
        int processIndex = FindColumn(headers, "ProcessID");
        int displayedIndex = FindColumn(headers, "DisplayedTime");
        if (displayedIndex < 0)
        {
            displayedIndex = FindColumn(headers, "MsBetweenDisplayChange");
        }
        int presentedIndex = FindColumn(headers, "MsBetweenPresents");
        bool cpuFrameTime = false;
        if (presentedIndex < 0)
        {
            presentedIndex = FindColumn(headers, "FrameTime");
            cpuFrameTime = presentedIndex >= 0;
        }
        int cpuBusyIndex = FindColumn(headers, "CPUBusy");
        int gpuBusyIndex = FindColumn(headers, "GPUBusy");
        if (gpuBusyIndex < 0)
        {
            gpuBusyIndex = FindColumn(headers, "MsGPUActive");
        }
        if (processIndex < 0 || (displayedIndex < 0 && presentedIndex < 0))
        {
            throw new InvalidDataException(
                "The capture lacks ProcessID and supported frame interval columns (DisplayedTime, FrameTime, or legacy MsBetween columns). Use the PresentMon console application.");
        }

        var displayedIntervals = new List<double>();
        var presentedIntervals = new List<double>();
        var gpuBusyTimes = new List<double>();
        var cpuBusyTimes = new List<double>();

        while (reader.ReadLine() is { } line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string[] fields = SplitCsvLine(line);
            if (!TryReadInt(fields, processIndex, out int processId) || processId != expectedProcessId)
            {
                continue;
            }

            AddValidInterval(fields, displayedIndex, displayedIntervals);
            AddValidInterval(fields, presentedIndex, presentedIntervals);
            AddValidInterval(fields, gpuBusyIndex, gpuBusyTimes);
            AddValidInterval(fields, cpuBusyIndex, cpuBusyTimes);
        }

        List<double> intervals;
        string basis;
        if (displayedIntervals.Count >= MinimumFrames)
        {
            intervals = displayedIntervals;
            basis = "Displayed frame intervals";
        }
        else if (presentedIntervals.Count >= MinimumFrames)
        {
            intervals = presentedIntervals;
            basis = cpuFrameTime ? "CPU frame intervals" : "Presented frame intervals";
        }
        else
        {
            throw new InvalidDataException(
                "Too few valid game frames were captured. Keep the game rendering in the foreground and try again.");
        }

        intervals.Sort();
        double totalMilliseconds = intervals.Sum();
        double averageFrametime = totalMilliseconds / intervals.Count;
        double p99Frametime = intervals[(int)Math.Ceiling(intervals.Count * 0.99) - 1];

        return new FrameMetrics(
            intervals.Count,
            1000 / averageFrametime,
            1000 / p99Frametime,
            averageFrametime,
            p99Frametime,
            totalMilliseconds / 1000,
            basis,
            gpuBusyTimes.Count >= MinimumFrames ? gpuBusyTimes.Average() : null,
            cpuBusyTimes.Count >= MinimumFrames ? cpuBusyTimes.Average() : null,
            presentedIntervals.Count >= MinimumFrames ? presentedIntervals.Average() : null);
    }

    private static void AddValidInterval(string[] fields, int index, ICollection<double> values)
    {
        if (TryReadInterval(fields, index, out double interval))
        {
            values.Add(interval);
        }
    }

    internal static bool TryReadInterval(string[] fields, int index, out double interval)
    {
        interval = 0;
        return index >= 0
            && index < fields.Length
            && double.TryParse(fields[index], NumberStyles.Float, CultureInfo.InvariantCulture, out interval)
            && double.IsFinite(interval)
            && interval > 0
            && interval < 1000;
    }

    internal static bool TryReadInt(string[] fields, int index, out int value)
    {
        value = 0;
        return index >= 0
            && index < fields.Length
            && int.TryParse(fields[index], NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    internal static int FindColumn(string[] headers, string name) =>
        Array.FindIndex(headers, header => string.Equals(header.Trim('\uFEFF', ' '), name, StringComparison.OrdinalIgnoreCase));

    internal static string[] SplitCsvLine(string line)
    {
        var fields = new List<string>();
        var current = new System.Text.StringBuilder();
        bool quoted = false;

        for (int index = 0; index < line.Length; index++)
        {
            char character = line[index];
            if (character == '"')
            {
                if (quoted && index + 1 < line.Length && line[index + 1] == '"')
                {
                    current.Append('"');
                    index++;
                }
                else
                {
                    quoted = !quoted;
                }
            }
            else if (character == ',' && !quoted)
            {
                fields.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(character);
            }
        }

        fields.Add(current.ToString());
        return fields.ToArray();
    }
}
