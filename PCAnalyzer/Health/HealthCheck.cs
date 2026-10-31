namespace PCAnalyzer.Health;

public enum HealthStatus
{
    Good,
    Warning,
    Problem,
    Unsupported
}

/// <summary>One read-only finding: what was checked, what was found, and how to fix it.</summary>
public sealed record HealthCheckItem(string Name, HealthStatus Status, string Finding, string Fix)
{
    public string StatusDisplay => Status switch
    {
        HealthStatus.Good => "OK",
        HealthStatus.Warning => "Check",
        HealthStatus.Problem => "Fix",
        _ => "Unsupported"
    };

    public static HealthCheckItem Unsupported(string name, string reason) =>
        new(name, HealthStatus.Unsupported, reason, "Windows does not expose this on this PC.");
}

/// <summary>
/// The decision rules behind each health check, kept free of Windows calls so they can be
/// verified with fixed inputs.
/// </summary>
public static class HealthRules
{
    /// <summary>A driver older than this many days is flagged.</summary>
    public const int DriverAgeWarningDays = 183;

    /// <summary>Memory running more than this share below its rated speed is flagged.</summary>
    public const double RamSpeedTolerance = 0.03;

    public static HealthCheckItem RamSpeed(IReadOnlyList<(uint? RatedMts, uint? ConfiguredMts)> modules)
    {
        const string name = "RAM speed";
        (uint Rated, uint Configured)[] known = modules
            .Where(module => module.RatedMts is > 0 && module.ConfiguredMts is > 0)
            .Select(module => (module.RatedMts!.Value, module.ConfiguredMts!.Value))
            .ToArray();
        if (known.Length == 0)
        {
            return HealthCheckItem.Unsupported(name, "Windows did not report the memory speed.");
        }

        uint rated = known.Min(module => module.Rated);
        uint configured = known.Min(module => module.Configured);
        if (configured < rated * (1 - RamSpeedTolerance))
        {
            return new HealthCheckItem(
                name,
                HealthStatus.Problem,
                $"Running at {configured} MT/s, below the {rated} MT/s the modules report.",
                "Enable XMP (Intel) or EXPO (AMD) in your BIOS memory settings. Faster RAM raises CPU-bound FPS and 1% lows.");
        }

        return new HealthCheckItem(
            name,
            HealthStatus.Good,
            $"Running at {configured} MT/s (modules report {rated} MT/s).",
            "If the box of your RAM kit lists a higher speed, enable XMP/EXPO in BIOS to reach it.");
    }

    public static HealthCheckItem RefreshRate(int? currentHz, int? maximumHz)
    {
        const string name = "Monitor refresh rate";
        if (currentHz is not > 1 || maximumHz is not > 1)
        {
            return HealthCheckItem.Unsupported(name, "The display did not report its refresh rates.");
        }

        if (currentHz < maximumHz)
        {
            return new HealthCheckItem(
                name,
                HealthStatus.Problem,
                $"Running at {currentHz} Hz, but the display supports {maximumHz} Hz at this resolution.",
                $"Settings > System > Display > Advanced display > Choose a refresh rate > {maximumHz} Hz. Use DisplayPort or HDMI 2.1 if it is missing.");
        }

        return new HealthCheckItem(name, HealthStatus.Good, $"Running at the maximum {currentHz} Hz.", "No change needed.");
    }

    public static HealthCheckItem DriverAge(string gpuName, DateTime? driverDate, DateTime today)
    {
        string name = "GPU driver";
        if (driverDate is not { } date)
        {
            return HealthCheckItem.Unsupported(name, "Windows did not report the GPU driver date.");
        }

        int days = (int)(today.Date - date.Date).TotalDays;
        string finding = $"{gpuName}: driver from {date:d} ({Math.Max(days, 0)} days old).";
        return days > DriverAgeWarningDays
            ? new HealthCheckItem(
                name,
                HealthStatus.Warning,
                finding,
                "Install the latest driver from NVIDIA, AMD or Intel. New drivers often fix stutter and add per-game optimizations.")
            : new HealthCheckItem(name, HealthStatus.Good, finding, "No change needed.");
    }

    public static HealthCheckItem PowerMode(string planName, bool isPowerSaverPlan, bool isEfficiencyOverlay, bool onBattery)
    {
        const string name = "Power mode";
        if (isPowerSaverPlan)
        {
            return new HealthCheckItem(
                name,
                HealthStatus.Problem,
                $"The {planName} plan caps CPU and GPU speed.",
                "Switch to Balanced or High performance in Control Panel > Power Options, or apply the Power plan tweak below.");
        }

        if (isEfficiencyOverlay)
        {
            return new HealthCheckItem(
                name,
                HealthStatus.Warning,
                $"{planName} plan with power mode set to Best power efficiency{(onBattery ? " (on battery)" : string.Empty)}.",
                onBattery
                    ? "Plug in the charger and set Settings > System > Power > Power mode to Best performance while gaming."
                    : "Set Settings > System > Power > Power mode to Balanced or Best performance.");
        }

        return new HealthCheckItem(
            name,
            onBattery ? HealthStatus.Warning : HealthStatus.Good,
            $"{planName} plan{(onBattery ? ", running on battery" : string.Empty)}.",
            onBattery ? "Laptops limit CPU and GPU power on battery. Plug in while gaming." : "No change needed.");
    }
}
