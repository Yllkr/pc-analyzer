namespace PCAnalyzer.Models;

public sealed record ScanResult(
    SystemSnapshot SystemSnapshot,
    IReadOnlyList<ProcessInfo> AllProcesses,
    IReadOnlyList<ProcessInfo> TopCpuProcesses,
    IReadOnlyList<ProcessInfo> TopMemoryProcesses,
    IReadOnlyList<StartupApp> StartupApplications,
    int PotentialGamingImpactCount);
