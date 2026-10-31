using System.Security.Principal;

namespace PCAnalyzer.Optimization.Tweaks;

/// <summary>What a tweak found on this PC before anything was changed.</summary>
public sealed record TweakState(bool Supported, bool IsApplied, string Display)
{
    public static TweakState Unsupported(string reason) => new(false, false, reason);
}

/// <summary>
/// An optimization shown as a card in the Tweaks tab. It is an ordinary
/// <see cref="IOptimizationAction"/>, so it is applied, logged, persisted, and restored by the
/// <see cref="OptimizationEngine"/> like every other action.
/// </summary>
public interface ITweak : IOptimizationAction
{
    /// <summary>The honest, measurable effect to expect. Never a promised FPS number.</summary>
    string ExpectedBenefit { get; }

    /// <summary>For Advanced tweaks: what the user gives up, shown before applying.</summary>
    string TradeOff { get; }

    bool RequiresAdministrator { get; }

    bool RequiresRestart { get; }

    Task<TweakState> DetectAsync(CancellationToken cancellationToken);
}

public static class Elevation
{
    public static bool IsElevated
    {
        get
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }
}
