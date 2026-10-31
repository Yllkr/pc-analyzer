using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace PCAnalyzer.Health;

/// <summary>
/// Read-only checks that explain common reasons a gaming PC is slower than it should be.
/// Nothing here changes Windows; each probe that Windows cannot answer reports Unsupported.
/// </summary>
public sealed class SystemHealthService
{
    public Task<IReadOnlyList<HealthCheckItem>> RunAsync(CancellationToken cancellationToken) =>
        Task.Run<IReadOnlyList<HealthCheckItem>>(() =>
        {
            var items = new List<HealthCheckItem>();
            items.Add(Safely("RAM speed", CheckRamSpeed));
            cancellationToken.ThrowIfCancellationRequested();
            items.Add(Safely("Monitor refresh rate", CheckRefreshRate));
            cancellationToken.ThrowIfCancellationRequested();
            items.AddRange(SafelyMany("GPU driver", CheckDrivers));
            cancellationToken.ThrowIfCancellationRequested();
            items.Add(Safely("Power mode", CheckPower));
            items.Add(Safely("GPU scheduling (HAGS)", CheckHags));
            items.Add(Safely("Game Mode", CheckGameMode));
            items.Add(Safely("Memory Integrity", CheckMemoryIntegrity));
            return items;
        }, cancellationToken);

    private static HealthCheckItem Safely(string name, Func<HealthCheckItem> check)
    {
        try
        {
            return check();
        }
        catch (Exception exception) when (exception is ManagementException or COMException
            or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException)
        {
            return HealthCheckItem.Unsupported(name, "Windows did not answer this check.");
        }
    }

    private static IEnumerable<HealthCheckItem> SafelyMany(string name, Func<IReadOnlyList<HealthCheckItem>> check)
    {
        try
        {
            return check();
        }
        catch (Exception exception) when (exception is ManagementException or COMException
            or UnauthorizedAccessException or InvalidOperationException)
        {
            return [HealthCheckItem.Unsupported(name, "Windows did not answer this check.")];
        }
    }

    private static HealthCheckItem CheckRamSpeed()
    {
        var modules = new List<(uint?, uint?)>();
        using var searcher = new ManagementObjectSearcher("SELECT Speed, ConfiguredClockSpeed FROM Win32_PhysicalMemory");
        foreach (ManagementBaseObject module in searcher.Get())
        {
            using (module)
            {
                modules.Add((ToUInt(module["Speed"]), ToUInt(module["ConfiguredClockSpeed"])));
            }
        }

        return HealthRules.RamSpeed(modules);
    }

    private static IReadOnlyList<HealthCheckItem> CheckDrivers()
    {
        var items = new List<HealthCheckItem>();
        using var searcher = new ManagementObjectSearcher("SELECT Name, DriverDate, PNPDeviceID FROM Win32_VideoController");
        foreach (ManagementBaseObject controller in searcher.Get())
        {
            using (controller)
            {
                string name = controller["Name"] as string ?? "GPU";
                string device = controller["PNPDeviceID"] as string ?? string.Empty;
                // Skip remote-desktop, virtual, and basic display adapters; they have no gaming driver.
                if (!device.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                DateTime? date = controller["DriverDate"] is string text && text.Length >= 8
                    && DateTime.TryParseExact(text[..8], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsed)
                        ? parsed
                        : null;
                items.Add(HealthRules.DriverAge(name, date, DateTime.Today));
            }
        }

        return items.Count > 0 ? items : [HealthCheckItem.Unsupported("GPU driver", "No physical display adapter was reported.")];
    }

    private static HealthCheckItem CheckRefreshRate()
    {
        var current = new DevMode { Size = (short)Marshal.SizeOf<DevMode>() };
        if (!EnumDisplaySettings(null, EnumCurrentSettings, ref current))
        {
            return HealthRules.RefreshRate(null, null);
        }

        int maximum = current.DisplayFrequency;
        var mode = new DevMode { Size = (short)Marshal.SizeOf<DevMode>() };
        for (int index = 0; EnumDisplaySettings(null, index, ref mode); index++)
        {
            if (mode.PelsWidth == current.PelsWidth && mode.PelsHeight == current.PelsHeight)
            {
                maximum = Math.Max(maximum, mode.DisplayFrequency);
            }
        }

        return HealthRules.RefreshRate(current.DisplayFrequency, maximum);
    }

    private static HealthCheckItem CheckPower()
    {
        PowerStatus power = PowerStatusProbe.Read();
        return power.ActiveScheme is null
            ? HealthCheckItem.Unsupported("Power mode", "The active power plan could not be read.")
            : HealthRules.PowerMode(power.PlanName, power.IsPowerSaverPlan, power.IsEfficiencyOverlay, power.OnBattery);
    }

    private static HealthCheckItem CheckHags()
    {
        const string name = "GPU scheduling (HAGS)";
        HagsCapability? capability = HagsProbe.Query();
        if (capability is null)
        {
            return HealthCheckItem.Unsupported(name, "The graphics driver did not report scheduling support.");
        }

        if (!capability.Supported)
        {
            return HealthCheckItem.Unsupported(name, "Your GPU or driver does not support hardware-accelerated GPU scheduling.");
        }

        return capability.Enabled
            ? new HealthCheckItem(name, HealthStatus.Good, "On.", "No change needed.")
            : new HealthCheckItem(name, HealthStatus.Warning, "Off.",
                "Turn it on with the GPU scheduling tweak below (restart required). Needed for DLSS Frame Generation.");
    }

    private static HealthCheckItem CheckGameMode()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\GameBar");
        bool off = key?.GetValue("AutoGameModeEnabled") is 0;
        return off
            ? new HealthCheckItem("Game Mode", HealthStatus.Warning, "Off.", "Turn it on with the Game Mode tweak below.")
            : new HealthCheckItem("Game Mode", HealthStatus.Good, "On.", "No change needed.");
    }

    private static HealthCheckItem CheckMemoryIntegrity()
    {
        using RegistryKey? key = Registry.LocalMachine.OpenSubKey(
            @"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity");
        bool on = key?.GetValue("Enabled") is 1;
        return on
            ? new HealthCheckItem("Memory Integrity", HealthStatus.Good,
                "On. Protects the Windows kernel; can cost a few percent FPS on some CPUs.",
                "Keep it on unless you accept lower security (see Advanced tweaks).")
            : new HealthCheckItem("Memory Integrity", HealthStatus.Good, "Off.",
                "Windows Security > Device security > Core isolation turns it back on.");
    }

    private static uint? ToUInt(object? value) => value switch
    {
        uint number => number,
        int number when number > 0 => (uint)number,
        _ => null
    };

    private const int EnumCurrentSettings = -1;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettings(string? deviceName, int modeNumber, ref DevMode devMode);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        public short SpecVersion;
        public short DriverVersion;
        public short Size;
        public short DriverExtra;
        public int Fields;
        public int PositionX;
        public int PositionY;
        public int DisplayOrientation;
        public int DisplayFixedOutput;
        public short Color;
        public short Duplex;
        public short YResolution;
        public short TTOption;
        public short Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string FormName;
        public short LogPixels;
        public int BitsPerPel;
        public int PelsWidth;
        public int PelsHeight;
        public int DisplayFlags;
        public int DisplayFrequency;
        public int IcmMethod;
        public int IcmIntent;
        public int MediaType;
        public int DitherType;
        public int Reserved1;
        public int Reserved2;
        public int PanningWidth;
        public int PanningHeight;
    }
}
