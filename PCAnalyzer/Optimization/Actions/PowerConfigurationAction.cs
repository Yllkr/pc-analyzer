using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using PCAnalyzer.Health;
using PCAnalyzer.Models;
using PCAnalyzer.Optimization.Tweaks;

namespace PCAnalyzer.Optimization.Actions;

public sealed partial class PowerConfigurationAction : ITweak
{
    public const string ActionId = "POWER_CONFIGURATION";

    private static readonly Guid HighPerformanceScheme =
        new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    private static readonly Guid UltimatePerformanceScheme =
        new("e9a42b02-d5df-448d-aa00-03f14749eb61");

    private readonly string _powerCfgPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System),
        "powercfg.exe");

    public string Id => ActionId;

    public string Name => "High performance power plan";

    public string Description =>
        "Switches a desktop PC to the High performance power plan and remembers the original plan.";

    public string ExpectedBenefit =>
        "Keeps CPU clocks up between frames, which can steady frame times in CPU-bound games. Uses more power at idle. High performance is used instead of Ultimate Performance, which can cause extra heat on modern CPUs for no gain.";

    public string TradeOff => string.Empty;

    public bool RequiresAdministrator => false;

    public bool RequiresRestart => false;

    public OptimizationRiskLevel RiskLevel => OptimizationRiskLevel.Safe;

    public Task<TweakState> DetectAsync(CancellationToken cancellationToken)
    {
        PowerStatus power = PowerStatusProbe.Read();
        if (power.HasBattery)
        {
            return Task.FromResult(TweakState.Unsupported(
                $"{power.PlanName} plan. Laptops keep their plan; use Settings > System > Power > Power mode instead."));
        }

        bool performance = power.ActiveScheme is { } scheme
            && (scheme == HighPerformanceScheme || scheme == UltimatePerformanceScheme
                || power.PlanName.Contains("performance", StringComparison.OrdinalIgnoreCase));
        return Task.FromResult(new TweakState(true, performance, $"{power.PlanName} plan"));
    }

    public bool IsPersistent => true;

    public bool IsReversible => true;

    public Task<OptimizationAvailability> CanApplyAsync(
        OptimizationContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!UsesPerformanceScheme(context.Profile))
        {
            return Task.FromResult(OptimizationAvailability.Available);
        }

        if (!File.Exists(_powerCfgPath))
        {
            return Task.FromResult(new OptimizationAvailability(
                false,
                OptimizationResultStatus.Unsupported,
                "Windows power configuration utility is unavailable."));
        }

        if (!IsBatterylessSystem())
        {
            return Task.FromResult(new OptimizationAvailability(
                false,
                OptimizationResultStatus.Unsupported,
                "Automatic power-scheme switching is skipped on battery-capable or unknown-power devices."));
        }

        return Task.FromResult(OptimizationAvailability.Available);
    }

    public async Task<OptimizationActionResult> ApplyAsync(
        OptimizationContext context,
        CancellationToken cancellationToken)
    {
        AppliedOptimizationState? managedState = context.Settings.AppliedOptimizationStates
            .LastOrDefault(state => string.Equals(state.ActionId, Id, StringComparison.Ordinal));

        if (!UsesPerformanceScheme(context.Profile))
        {
            if (managedState is null)
            {
                return Result(
                    OptimizationResultStatus.AlreadyOptimized,
                    "No PCAnalyzer-managed performance power scheme is active.");
            }

            return await RestoreAsync(context, managedState, cancellationToken).ConfigureAwait(false);
        }

        PowerCfgResult activeResult = await RunPowerCfgAsync(["/getactivescheme"], cancellationToken)
            .ConfigureAwait(false);
        if (!activeResult.Succeeded || !TryReadFirstGuid(activeResult.Output, out Guid currentScheme))
        {
            return Result(OptimizationResultStatus.Failed, "Unable to detect the active Windows power scheme.");
        }

        PowerCfgResult listResult = await RunPowerCfgAsync(["/list"], cancellationToken)
            .ConfigureAwait(false);
        if (!listResult.Succeeded)
        {
            return Result(OptimizationResultStatus.Failed, "Unable to enumerate available Windows power schemes.");
        }

        Dictionary<Guid, string> schemes = ReadSchemes(listResult.Output);
        if (IsPerformanceScheme(currentScheme, schemes))
        {
            return Result(
                OptimizationResultStatus.AlreadyOptimized,
                "A performance-oriented Windows power scheme is already active.");
        }

        // High performance is preferred over Ultimate Performance, which disables idle states
        // and can cause thermal throttling on modern CPUs.
        Guid? targetScheme = schemes.Keys
            .Where(scheme => scheme == HighPerformanceScheme
                || (scheme != UltimatePerformanceScheme
                    && schemes[scheme].Contains("High performance", StringComparison.OrdinalIgnoreCase)))
            .Cast<Guid?>()
            .FirstOrDefault();
        bool created = false;

        if (targetScheme is null)
        {
            // Many recent PCs hide High performance. Windows can recreate it from its template.
            PowerCfgResult duplicate = await RunPowerCfgAsync(
                ["/duplicatescheme", HighPerformanceScheme.ToString("D")],
                cancellationToken).ConfigureAwait(false);
            if (duplicate.Succeeded && TryReadFirstGuid(duplicate.Output, out Guid duplicated))
            {
                targetScheme = duplicated;
                created = true;
            }
            else
            {
                targetScheme = schemes.Keys.Where(scheme => IsPerformanceScheme(scheme, schemes)).Cast<Guid?>().FirstOrDefault();
                if (targetScheme is null)
                {
                    return Result(
                        OptimizationResultStatus.Unsupported,
                        "No High performance plan is available and Windows would not create one; nothing was changed.");
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        PowerCfgResult applyResult = await RunPowerCfgAsync(
            ["/setactive", targetScheme.Value.ToString("D")],
            CancellationToken.None).ConfigureAwait(false);
        if (!applyResult.Succeeded)
        {
            return Result(OptimizationResultStatus.Failed, "Windows rejected the power-scheme change.");
        }

        PowerCfgResult verificationResult = await RunPowerCfgAsync(["/getactivescheme"], CancellationToken.None)
            .ConfigureAwait(false);
        if (!verificationResult.Succeeded
            || !TryReadFirstGuid(verificationResult.Output, out Guid verifiedScheme)
            || verifiedScheme != targetScheme.Value)
        {
            await RunPowerCfgAsync(
                ["/setactive", currentScheme.ToString("D")],
                CancellationToken.None).ConfigureAwait(false);
            if (created)
            {
                await RunPowerCfgAsync(["/delete", targetScheme.Value.ToString("D")], CancellationToken.None)
                    .ConfigureAwait(false);
            }

            return Result(
                OptimizationResultStatus.Failed,
                "The power-scheme change could not be verified and the original scheme was restored.");
        }

        var state = new AppliedOptimizationState(
            Id,
            currentScheme.ToString("D"),
            targetScheme.Value.ToString("D") + (created ? CreatedMarker : string.Empty),
            DateTimeOffset.Now,
            context.Profile);

        string schemeName = schemes.TryGetValue(targetScheme.Value, out string? name) && name.Length > 0
            ? name
            : "High performance";
        return Result(
            OptimizationResultStatus.Applied,
            $"The {schemeName} power plan is now active. The previous plan was saved for Restore.",
            state);
    }

    public async Task<OptimizationActionResult> RestoreAsync(
        OptimizationContext context,
        AppliedOptimizationState state,
        CancellationToken cancellationToken)
    {
        bool created = state.AppliedValue.EndsWith(CreatedMarker, StringComparison.Ordinal);
        string appliedText = created ? state.AppliedValue[..^CreatedMarker.Length] : state.AppliedValue;
        if (!Guid.TryParse(state.PreviousValue, out Guid previousScheme)
            || !Guid.TryParse(appliedText, out Guid appliedScheme))
        {
            return Result(OptimizationResultStatus.Failed, "The saved power-scheme restore state is invalid.");
        }

        PowerCfgResult activeResult = await RunPowerCfgAsync(["/getactivescheme"], cancellationToken)
            .ConfigureAwait(false);
        if (!activeResult.Succeeded || !TryReadFirstGuid(activeResult.Output, out Guid currentScheme))
        {
            return Result(OptimizationResultStatus.Failed, "Unable to detect the active power scheme for restore.");
        }

        if (currentScheme != appliedScheme)
        {
            return Result(
                OptimizationResultStatus.Restored,
                "The power scheme was changed outside PCAnalyzer, so no value was overwritten and the saved state was cleared.");
        }

        PowerCfgResult listResult = await RunPowerCfgAsync(["/list"], cancellationToken)
            .ConfigureAwait(false);
        if (!listResult.Succeeded || !ReadGuids(listResult.Output).Contains(previousScheme))
        {
            return Result(
                OptimizationResultStatus.Failed,
                "The original power scheme is no longer available, so PCAnalyzer left the current scheme unchanged.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        PowerCfgResult restoreResult = await RunPowerCfgAsync(
            ["/setactive", previousScheme.ToString("D")],
            CancellationToken.None).ConfigureAwait(false);
        if (!restoreResult.Succeeded)
        {
            return Result(OptimizationResultStatus.Failed, "Windows rejected the power-scheme restore request.");
        }

        PowerCfgResult verificationResult = await RunPowerCfgAsync(["/getactivescheme"], CancellationToken.None)
            .ConfigureAwait(false);
        if (!verificationResult.Succeeded
            || !TryReadFirstGuid(verificationResult.Output, out Guid verifiedScheme)
            || verifiedScheme != previousScheme)
        {
            return Result(OptimizationResultStatus.Failed, "The original power scheme could not be verified after restore.");
        }

        if (created)
        {
            // Remove the plan PCAnalyzer created so Restore leaves no trace.
            await RunPowerCfgAsync(["/delete", appliedScheme.ToString("D")], CancellationToken.None)
                .ConfigureAwait(false);
        }

        return Result(OptimizationResultStatus.Restored, "The original Windows power scheme was restored.");
    }

    private OptimizationActionResult Result(
        OptimizationResultStatus status,
        string message,
        AppliedOptimizationState? state = null) =>
        new(Id, Name, RiskLevel, status, message, state);

    private async Task<PowerCfgResult> RunPowerCfgAsync(
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var startInfo = new ProcessStartInfo
        {
            FileName = _powerCfgPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using Process? process = Process.Start(startInfo);
        if (process is null)
        {
            return new PowerCfgResult(false, string.Empty);
        }

        Task<string> outputTask = process.StandardOutput.ReadToEndAsync();
        Task<string> errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        string output = await outputTask.ConfigureAwait(false);
        string error = await errorTask.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        return new PowerCfgResult(process.ExitCode == 0, $"{output}{Environment.NewLine}{error}");
    }

    private const string CreatedMarker = ";created";

    public static bool UsesPerformanceScheme(PerformanceMode mode) =>
        mode is PerformanceMode.MaximumFps or PerformanceMode.LowLatency;

    private static bool IsPerformanceScheme(Guid scheme, IReadOnlyDictionary<Guid, string> schemes) =>
        scheme == HighPerformanceScheme
        || scheme == UltimatePerformanceScheme
        // "Unlock Ultimate Performance" creates a copy with a random GUID; recognize it by name.
        || (schemes.TryGetValue(scheme, out string? name)
            && (name.Contains("Ultimate Performance", StringComparison.OrdinalIgnoreCase)
                || name.Contains("High performance", StringComparison.OrdinalIgnoreCase)));

    private static Dictionary<Guid, string> ReadSchemes(string text)
    {
        var schemes = new Dictionary<Guid, string>();
        foreach (string line in text.Split('\n'))
        {
            Match guid = GuidPattern().Match(line);
            if (!guid.Success)
            {
                continue;
            }

            int open = line.IndexOf('(', guid.Index);
            int close = open >= 0 ? line.IndexOf(')', open) : -1;
            schemes[Guid.Parse(guid.Value)] = open >= 0 && close > open ? line[(open + 1)..close].Trim() : string.Empty;
        }

        return schemes;
    }

    private static bool IsBatterylessSystem()
    {
        return GetSystemPowerStatus(out SystemPowerStatus status)
            && status.BatteryFlag == 0x80;
    }

    private static bool TryReadFirstGuid(string text, out Guid guid)
    {
        Match match = GuidPattern().Match(text);
        return Guid.TryParse(match.Value, out guid);
    }

    private static HashSet<Guid> ReadGuids(string text) =>
        GuidPattern()
            .Matches(text)
            .Select(match => Guid.Parse(match.Value))
            .ToHashSet();

    [GeneratedRegex(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex GuidPattern();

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

    private sealed record PowerCfgResult(bool Succeeded, string Output);
}
