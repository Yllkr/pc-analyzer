using System.ComponentModel;
using System.ServiceProcess;
using System.Text.Json;
using PCAnalyzer.Services;

namespace PCAnalyzer.Optimization.Tweaks;

/// <summary>
/// Disables a short list of background services that do not help games. Each service's
/// original start type and running state are saved and put back exactly on Undo.
/// </summary>
public sealed class BackgroundServicesTweak : ITweak
{
    public const string ActionId = "TWEAK_BACKGROUND_SERVICES";

    /// <summary>SysMain preloads apps into RAM; DiagTrack uploads telemetry. Neither is needed to play.</summary>
    public static readonly IReadOnlyList<string> ServiceNames = ["SysMain", "DiagTrack"];

    public string Id => ActionId;
    public string Name => "Disable SysMain and telemetry services";
    public string Description =>
        "Disables SysMain (Superfetch app preloading) and DiagTrack (Connected User Experiences and Telemetry).";
    public string ExpectedBenefit =>
        "Less background disk and CPU activity, which can reduce stutter on HDDs or low-RAM PCs. Little to no change on fast NVMe systems.";
    public string TradeOff =>
        "Apps you use often may open a little slower without SysMain preloading, and Windows sends less diagnostic data (Feedback Hub and some troubleshooters work less well).";
    public OptimizationRiskLevel RiskLevel => OptimizationRiskLevel.Advanced;
    public bool RequiresAdministrator => true;
    public bool RequiresRestart => false;
    public bool IsPersistent => true;
    public bool IsReversible => true;

    public Task<TweakState> DetectAsync(CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            ServiceSnapshot[] services = ServiceNames.Select(WindowsServiceControl.Capture).OfType<ServiceSnapshot>().ToArray();
            if (services.Length == 0)
            {
                return TweakState.Unsupported("Unsupported: these services are not installed on this PC.");
            }

            bool disabled = services.All(service => service.StartType == WindowsServiceControl.DisabledStart);
            string display = string.Join(", ", services.Select(service =>
                $"{service.Name}: {(service.StartType == WindowsServiceControl.DisabledStart ? "disabled" : service.WasRunning ? "running" : "stopped")}"));
            return new TweakState(true, disabled, display);
        }, cancellationToken);

    public Task<OptimizationAvailability> CanApplyAsync(OptimizationContext context, CancellationToken cancellationToken) =>
        Task.FromResult(Elevation.IsElevated
            ? OptimizationAvailability.Available
            : new OptimizationAvailability(false, OptimizationResultStatus.RequiresUserApproval,
                "Needs administrator rights. Restart PC Analyzer as administrator and apply again."));

    public Task<OptimizationActionResult> ApplyAsync(OptimizationContext context, CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            ServiceSnapshot[] originals = ServiceNames
                .Select(WindowsServiceControl.Capture)
                .OfType<ServiceSnapshot>()
                .Where(service => service.StartType != WindowsServiceControl.DisabledStart || service.WasRunning)
                .ToArray();
            if (originals.Length == 0)
            {
                return Result(OptimizationResultStatus.AlreadyOptimized, "These services are already disabled or not installed.");
            }

            var changed = new List<ServiceSnapshot>();
            try
            {
                foreach (ServiceSnapshot service in originals)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    WindowsServiceControl.SetStartType(service.Name, WindowsServiceControl.DisabledStart, false);
                    changed.Add(service);
                    WindowsServiceControl.Stop(service.Name);
                }
            }
            catch (Exception exception) when (exception is InvalidOperationException or Win32Exception
                or System.ServiceProcess.TimeoutException or OperationCanceledException)
            {
                // Put back whatever was already changed so nothing is left half-applied.
                foreach (ServiceSnapshot service in changed)
                {
                    TryRestore(service);
                }

                return Result(OptimizationResultStatus.Failed, $"Nothing was changed: {exception.Message}");
            }

            return Result(
                OptimizationResultStatus.Applied,
                $"Disabled {string.Join(" and ", originals.Select(service => service.Name))}. Their original start types were saved for Undo.",
                new AppliedOptimizationState(Id, JsonSerializer.Serialize(originals), "disabled", DateTimeOffset.Now, context.Profile));
        }, cancellationToken);

    public Task<OptimizationActionResult> RestoreAsync(
        OptimizationContext context,
        AppliedOptimizationState state,
        CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            ServiceSnapshot[]? originals;
            try
            {
                originals = JsonSerializer.Deserialize<ServiceSnapshot[]>(state.PreviousValue);
            }
            catch (JsonException)
            {
                originals = null;
            }

            if (originals is null)
            {
                return Result(OptimizationResultStatus.Failed, "The saved service settings are unreadable, so nothing was changed.");
            }

            string[] failed = originals.Where(service => !TryRestore(service)).Select(service => service.Name).ToArray();
            return failed.Length == 0
                ? Result(OptimizationResultStatus.Restored, $"{string.Join(" and ", originals.Select(service => service.Name))} are back to their original start types.")
                : Result(OptimizationResultStatus.Failed, $"Could not restore {string.Join(", ", failed)}. Run PC Analyzer as administrator and try Undo again.");
        }, cancellationToken);

    private static bool TryRestore(ServiceSnapshot service)
    {
        try
        {
            WindowsServiceControl.Restore(service);
            return true;
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or System.ServiceProcess.TimeoutException)
        {
            return false;
        }
    }

    private OptimizationActionResult Result(
        OptimizationResultStatus status,
        string message,
        AppliedOptimizationState? state = null) =>
        new(Id, Name, RiskLevel, status, message, state);
}
