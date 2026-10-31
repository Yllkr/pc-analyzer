using System.Runtime.InteropServices;
using Microsoft.Win32;
using PCAnalyzer.Health;

namespace PCAnalyzer.Optimization.Tweaks;

public sealed class HardwareGpuSchedulingTweak : RegistryTweak
{
    public const string ActionId = "TWEAK_HAGS";
    private const string KeyPath = @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers";

    public override string Id => ActionId;
    public override string Name => "Hardware-accelerated GPU scheduling";
    public override string Description =>
        "Lets the graphics card manage its own memory queue instead of the CPU (Settings > Display > Graphics > Default graphics settings).";
    public override string ExpectedBenefit =>
        "Small latency and CPU savings on modern GPUs; required for DLSS Frame Generation. Often no visible FPS change.";
    public override OptimizationRiskLevel RiskLevel => OptimizationRiskLevel.Safe;
    public override bool RequiresRestart => true;
    protected override string AppliedDisplay => "On (or on after restart)";
    protected override string NotAppliedDisplay => "Off";

    protected override IReadOnlyList<RegistrySetting> Settings { get; } =
    [
        new(RegistryHive.LocalMachine, KeyPath, "HwSchMode", RegistryValueKind.DWord, 2)
    ];

    protected override string? UnsupportedReason() => HagsProbe.Query() switch
    {
        null => "Unsupported: the graphics driver did not report GPU scheduling support.",
        { Supported: false } => "Unsupported: your GPU or driver cannot do hardware GPU scheduling.",
        _ => null
    };

    public override async Task<TweakState> DetectAsync(CancellationToken cancellationToken)
    {
        TweakState state = await base.DetectAsync(cancellationToken).ConfigureAwait(false);
        return state is { Supported: true, IsApplied: false } && HagsProbe.Query() is { Enabled: true }
            ? new TweakState(true, true, "On (Windows default)")
            : state;
    }
}

public sealed class VisualEffectsTweak : RegistryTweak
{
    public const string ActionId = "TWEAK_VISUAL_EFFECTS";

    // The mask Windows writes for "Adjust for best performance" in System Properties.
    private static readonly byte[] BestPerformanceMask = [0x90, 0x12, 0x03, 0x80, 0x10, 0x00, 0x00, 0x00];

    public override string Id => ActionId;
    public override string Name => "Visual effects: best performance";
    public override string Description =>
        "Turns off window animations, fades, and shadows, like System Properties > Performance > Adjust for best performance. Fully applies after you sign out and back in.";
    public override string ExpectedBenefit =>
        "A snappier desktop on slow or older PCs. No in-game FPS change on a modern GPU.";
    public override OptimizationRiskLevel RiskLevel => OptimizationRiskLevel.Safe;
    protected override string NotAppliedDisplay => "Windows animations on";

    protected override IReadOnlyList<RegistrySetting> Settings { get; } =
    [
        new(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\VisualEffects", "VisualFXSetting", RegistryValueKind.DWord, 2),
        new(RegistryHive.CurrentUser, @"Control Panel\Desktop", "UserPreferencesMask", RegistryValueKind.Binary, BestPerformanceMask),
        new(RegistryHive.CurrentUser, @"Control Panel\Desktop\WindowMetrics", "MinAnimate", RegistryValueKind.String, "0")
    ];
}

public sealed class GameDvrTweak : RegistryTweak
{
    public const string ActionId = "TWEAK_GAME_DVR";

    public override string Id => ActionId;
    public override string Name => "Xbox Game Bar background recording";
    public override string Description =>
        "Turns off Game DVR (\"Record what happened\") so Windows stops keeping a rolling video buffer while you play.";
    public override string ExpectedBenefit =>
        "Frees GPU encoder and disk work during play; can smooth frame times on weaker PCs. Clips can no longer be captured with Win+Alt+G.";
    public override OptimizationRiskLevel RiskLevel => OptimizationRiskLevel.Safe;
    protected override string AppliedDisplay => "Background recording off";
    protected override string NotAppliedDisplay => "Background recording allowed";

    protected override IReadOnlyList<RegistrySetting> Settings { get; } =
    [
        new(RegistryHive.CurrentUser, @"System\GameConfigStore", "GameDVR_Enabled", RegistryValueKind.DWord, 0),
        new(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", RegistryValueKind.DWord, 0)
    ];
}

public sealed class MouseAccelerationTweak : RegistryTweak
{
    public const string ActionId = "TWEAK_MOUSE_ACCELERATION";
    private const string KeyPath = @"Control Panel\Mouse";

    public override string Id => ActionId;
    public override string Name => "Mouse acceleration off";
    public override string Description =>
        "Unticks \"Enhance pointer precision\" so the pointer moves the same distance for the same hand movement, at any speed.";
    public override string ExpectedBenefit =>
        "Consistent aim and muscle memory. No FPS change; most games with raw input are unaffected.";
    public override OptimizationRiskLevel RiskLevel => OptimizationRiskLevel.Safe;
    protected override string AppliedDisplay => "Acceleration off";
    protected override string NotAppliedDisplay => "Enhance pointer precision on";

    protected override IReadOnlyList<RegistrySetting> Settings { get; } =
    [
        new(RegistryHive.CurrentUser, KeyPath, "MouseSpeed", RegistryValueKind.String, "0"),
        new(RegistryHive.CurrentUser, KeyPath, "MouseThreshold1", RegistryValueKind.String, "0"),
        new(RegistryHive.CurrentUser, KeyPath, "MouseThreshold2", RegistryValueKind.String, "0")
    ];

    /// <summary>Pushes the stored values to the live pointer so no sign-out is needed.</summary>
    protected override void AfterChange()
    {
        int Value(string name) => int.TryParse(Read(RegistryHive.CurrentUser, KeyPath, name).Data, out int number) ? number : 0;
        int[] parameters = [Value("MouseThreshold1"), Value("MouseThreshold2"), Value("MouseSpeed")];
        SystemParametersInfo(SpiSetMouse, 0, parameters, SpifSendChange);
    }

    private const uint SpiSetMouse = 0x0004;
    private const uint SpifSendChange = 0x0002;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint action, uint param, int[] values, uint winIni);
}

public sealed class BackgroundAppsTweak : RegistryTweak
{
    public const string ActionId = "TWEAK_BACKGROUND_APPS";

    public override string Id => ActionId;
    public override string Name => "Block background apps";
    public override string Description =>
        "Stops Microsoft Store apps (Mail, Weather, Phone Link, and similar) from running in the background.";
    public override string ExpectedBenefit =>
        "A little less background CPU, memory and network use. Desktop programs like Discord or Steam are not affected.";
    public override string TradeOff =>
        "Store apps stop updating live tiles, receiving notifications, and syncing until you open them. Some apps, like Phone Link or Mail, may miss messages while closed.";
    public override OptimizationRiskLevel RiskLevel => OptimizationRiskLevel.Advanced;
    protected override string AppliedDisplay => "Background apps blocked";
    protected override string NotAppliedDisplay => "Background apps allowed";

    protected override IReadOnlyList<RegistrySetting> Settings { get; } =
    [
        new(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications", "GlobalUserDisabled", RegistryValueKind.DWord, 1),
        new(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Search", "BackgroundAppGlobalToggle", RegistryValueKind.DWord, 0)
    ];
}

public sealed class MemoryIntegrityTweak : RegistryTweak
{
    public const string ActionId = "TWEAK_MEMORY_INTEGRITY";
    private const string KeyPath = @"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity";

    public override string Id => ActionId;
    public override string Name => "Turn off Memory Integrity (VBS/HVCI)";
    public override string Description =>
        "Turns off Core isolation > Memory integrity, which runs kernel code checks inside a virtual machine.";
    public override string ExpectedBenefit =>
        "Some systems gain a few percent FPS, mostly older CPUs and CPU-bound games. Many modern PCs see no difference: measure before and after.";
    public override string TradeOff =>
        "Lowers security: malicious or vulnerable drivers can tamper with the Windows kernel more easily. Some anti-cheat titles (e.g. Valorant on Windows 11) require it on. Requires a restart.";
    public override OptimizationRiskLevel RiskLevel => OptimizationRiskLevel.Advanced;
    public override bool RequiresRestart => true;
    protected override string AppliedDisplay => "Memory integrity off";
    protected override string NotAppliedDisplay => "Memory integrity on (or not configured)";

    protected override IReadOnlyList<RegistrySetting> Settings { get; } =
    [
        new(RegistryHive.LocalMachine, KeyPath, "Enabled", RegistryValueKind.DWord, 0)
    ];

    protected override string? UnsupportedReason()
    {
        if (Read(RegistryHive.LocalMachine, KeyPath, "Locked").Data == "1")
        {
            return "Unsupported: Memory integrity is locked on by UEFI and cannot be changed here.";
        }

        return Read(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\DeviceGuard", "HypervisorEnforcedCodeIntegrity").Data is not null
            ? "Unsupported: Memory integrity is managed by an organization policy."
            : null;
    }
}
