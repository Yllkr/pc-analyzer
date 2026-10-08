namespace PCAnalyzer.Models;

public sealed record SystemSnapshot(
    double CpuUsagePercent,
    ulong UsedMemoryBytes,
    ulong TotalMemoryBytes,
    int ProcessCount,
    string WindowsDisplay)
{
    public static SystemSnapshot Empty { get; } = new(0, 0, 0, 0, "Detecting Windows…");

    public double MemoryUsagePercent => TotalMemoryBytes == 0
        ? 0
        : UsedMemoryBytes * 100d / TotalMemoryBytes;

    public string CpuDisplay => $"{CpuUsagePercent:F0}%";

    public string MemoryDisplay =>
        $"{ByteSizeFormatter.Format(UsedMemoryBytes)} / {ByteSizeFormatter.Format(TotalMemoryBytes)}";
}

public static class ByteSizeFormatter
{
    private const double Gigabyte = 1024d * 1024d * 1024d;
    private const double Megabyte = 1024d * 1024d;

    public static string Format(long bytes) => Format((ulong)Math.Max(bytes, 0));

    public static string Format(ulong bytes) => bytes >= Gigabyte
        ? $"{bytes / Gigabyte:F1} GB"
        : $"{bytes / Megabyte:F0} MB";
}
