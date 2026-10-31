using System.Runtime.InteropServices;

namespace PCAnalyzer.Health;

public sealed record PowerStatus(
    Guid? ActiveScheme,
    string PlanName,
    Guid? OverlayScheme,
    bool HasBattery,
    bool OnBattery)
{
    public static readonly Guid PowerSaverScheme = new("a1841308-3541-4fab-bc81-f71556f20b4a");
    public static readonly Guid HighPerformanceScheme = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    public static readonly Guid UltimatePerformanceScheme = new("e9a42b02-d5df-448d-aa00-03f14749eb61");

    /// <summary>Windows 11 "Best power efficiency" power mode.</summary>
    public static readonly Guid EfficiencyOverlay = new("961cc777-2547-4f9d-8174-7d86181b8a7a");

    public bool IsPowerSaverPlan => ActiveScheme == PowerSaverScheme
        || PlanName.Contains("Power saver", StringComparison.OrdinalIgnoreCase);

    public bool IsEfficiencyOverlay => OverlayScheme == EfficiencyOverlay;
}

/// <summary>Reads the active power plan, power mode, and battery state without changing anything.</summary>
public static class PowerStatusProbe
{
    public static PowerStatus Read()
    {
        Guid? scheme = null;
        string name = "Unknown";
        try
        {
            if (PowerGetActiveScheme(IntPtr.Zero, out IntPtr schemePointer) == 0)
            {
                Guid active = Marshal.PtrToStructure<Guid>(schemePointer);
                LocalFree(schemePointer);
                scheme = active;
                name = ReadFriendlyName(active) ?? "Unknown";
            }
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
        }

        Guid? overlay = null;
        try
        {
            if (PowerGetEffectiveOverlayScheme(out Guid effective) == 0)
            {
                overlay = effective;
            }
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            // Older Windows builds have no power-mode slider.
        }

        bool hasBattery = false, onBattery = false;
        if (GetSystemPowerStatus(out SystemPowerStatus status))
        {
            hasBattery = status.BatteryFlag is not 0x80 and not 0xFF;
            onBattery = hasBattery && status.AcLineStatus == 0;
        }

        return new PowerStatus(scheme, name, overlay, hasBattery, onBattery);
    }

    private static string? ReadFriendlyName(Guid scheme)
    {
        uint size = 0;
        if (PowerReadFriendlyName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ref size) != 0 || size == 0)
        {
            return null;
        }

        IntPtr buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            return PowerReadFriendlyName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, buffer, ref size) == 0
                ? Marshal.PtrToStringUni(buffer)
                : null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr rootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadFriendlyName(
        IntPtr rootPowerKey,
        ref Guid schemeGuid,
        IntPtr subGroupOfPowerSettingsGuid,
        IntPtr powerSettingGuid,
        IntPtr buffer,
        ref uint bufferSize);

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetEffectiveOverlayScheme(out Guid effectiveOverlayGuid);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus systemPowerStatus);

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte AcLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }
}
