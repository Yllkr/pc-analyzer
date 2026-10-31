using System.Runtime.InteropServices;
using PCAnalyzer.Models;

namespace PCAnalyzer.Services;

public sealed class SystemMonitorService : ISystemMonitorService
{
    private ulong _previousIdle;
    private ulong _previousKernel;
    private ulong _previousUser;

    public SystemMonitorService()
    {
        // Take the CPU baseline now so the first snapshot reports real usage instead of 0%.
        ReadCpuUsage();
    }

    public SystemSnapshot Sample(int processCount)
    {
        double cpuUsage = ReadCpuUsage();
        ReadMemory(out ulong usedMemory, out ulong totalMemory);
        string windowsDisplay = $"Windows build {Environment.OSVersion.Version.Build}\n{RuntimeInformation.OSArchitecture}";
        return new SystemSnapshot(cpuUsage, usedMemory, totalMemory, processCount, windowsDisplay);
    }

    private double ReadCpuUsage()
    {
        if (!GetSystemTimes(out FileTime idleTime, out FileTime kernelTime, out FileTime userTime))
        {
            return 0;
        }

        ulong idle = idleTime.ToUInt64();
        ulong kernel = kernelTime.ToUInt64();
        ulong user = userTime.ToUInt64();

        if (_previousKernel == 0 && _previousUser == 0)
        {
            _previousIdle = idle;
            _previousKernel = kernel;
            _previousUser = user;
            return 0;
        }

        ulong idleDelta = idle - _previousIdle;
        ulong kernelDelta = kernel - _previousKernel;
        ulong userDelta = user - _previousUser;
        ulong total = kernelDelta + userDelta;

        _previousIdle = idle;
        _previousKernel = kernel;
        _previousUser = user;

        return total == 0
            ? 0
            : Math.Clamp((total - idleDelta) * 100d / total, 0, 100);
    }

    private static void ReadMemory(out ulong usedMemory, out ulong totalMemory)
    {
        var status = new MemoryStatusEx
        {
            Length = (uint)Marshal.SizeOf<MemoryStatusEx>()
        };

        if (!GlobalMemoryStatusEx(ref status))
        {
            usedMemory = 0;
            totalMemory = 0;
            return;
        }

        totalMemory = status.TotalPhysical;
        usedMemory = status.TotalPhysical - status.AvailablePhysical;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(
        out FileTime idleTime,
        out FileTime kernelTime,
        out FileTime userTime);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint LowDateTime;
        public uint HighDateTime;

        public readonly ulong ToUInt64() => ((ulong)HighDateTime << 32) | LowDateTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }
}
