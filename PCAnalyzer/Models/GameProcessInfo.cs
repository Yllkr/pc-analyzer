namespace PCAnalyzer.Models;

public sealed record GameProcessInfo(
    int ProcessId,
    string Name,
    double CpuUsagePercent,
    long WorkingSetBytes);
