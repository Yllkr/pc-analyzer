using System.Globalization;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace PCAnalyzer.Optimization.Tweaks;

/// <summary>One registry value a tweak sets. A null desired value means "delete it".</summary>
public sealed record RegistrySetting(RegistryHive Hive, string KeyPath, string ValueName, RegistryValueKind Kind, object Desired);

/// <summary>The exact value found before a tweak was applied; Data is null when it was absent.</summary>
public sealed record SavedRegistryValue(RegistryHive Hive, string KeyPath, string ValueName, RegistryValueKind Kind, string? Data);

/// <summary>
/// A tweak made only of registry values. Apply saves every previous value exactly (including
/// "not present"), and Restore puts each one back unless it was changed again outside PC Analyzer.
/// </summary>
public abstract class RegistryTweak : ITweak
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    public abstract string Id { get; }
    public abstract string Name { get; }
    public abstract string Description { get; }
    public abstract string ExpectedBenefit { get; }
    public virtual string TradeOff => string.Empty;
    public abstract OptimizationRiskLevel RiskLevel { get; }
    public virtual bool RequiresRestart => false;
    public bool RequiresAdministrator => Settings.Any(setting => setting.Hive == RegistryHive.LocalMachine);
    public bool IsPersistent => true;
    public bool IsReversible => true;

    protected abstract IReadOnlyList<RegistrySetting> Settings { get; }

    /// <summary>Optional support check, e.g. whether the GPU supports the feature at all.</summary>
    protected virtual string? UnsupportedReason() => null;

    /// <summary>Lets Windows pick up a change immediately where it can.</summary>
    protected virtual void AfterChange()
    {
    }

    protected virtual string AppliedDisplay => "Applied";
    protected virtual string NotAppliedDisplay => "Windows default / your setting";

    public virtual Task<TweakState> DetectAsync(CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            if (UnsupportedReason() is { } reason)
            {
                return TweakState.Unsupported(reason);
            }

            bool applied = Settings.All(setting => Matches(setting, Read(setting.Hive, setting.KeyPath, setting.ValueName)));
            return new TweakState(true, applied, applied ? AppliedDisplay : NotAppliedDisplay);
        }, cancellationToken);

    public Task<OptimizationAvailability> CanApplyAsync(OptimizationContext context, CancellationToken cancellationToken)
    {
        if (UnsupportedReason() is { } reason)
        {
            return Task.FromResult(new OptimizationAvailability(false, OptimizationResultStatus.Unsupported, reason));
        }

        if (RequiresAdministrator && !Elevation.IsElevated)
        {
            return Task.FromResult(new OptimizationAvailability(
                false,
                OptimizationResultStatus.RequiresUserApproval,
                "Needs administrator rights. Restart PC Analyzer as administrator and apply again."));
        }

        return Task.FromResult(OptimizationAvailability.Available);
    }

    public Task<OptimizationActionResult> ApplyAsync(OptimizationContext context, CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var saved = new List<SavedRegistryValue>();
            foreach (RegistrySetting setting in Settings)
            {
                (RegistryValueKind? kind, string? data) = Read(setting.Hive, setting.KeyPath, setting.ValueName);
                saved.Add(new SavedRegistryValue(setting.Hive, setting.KeyPath, setting.ValueName, kind ?? setting.Kind, data));
            }

            if (Settings.All(setting => Matches(setting, Read(setting.Hive, setting.KeyPath, setting.ValueName))))
            {
                return Result(OptimizationResultStatus.AlreadyOptimized, $"{Name} is already in effect.");
            }

            try
            {
                foreach (RegistrySetting setting in Settings)
                {
                    Write(setting.Hive, setting.KeyPath, setting.ValueName, setting.Kind, setting.Desired);
                }

                AfterChange();
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                RestoreValues(saved, force: true);
                return Result(OptimizationResultStatus.Failed, $"Windows refused the change, so {Name} was left as it was.");
            }

            var state = new AppliedOptimizationState(
                Id,
                JsonSerializer.Serialize(saved, JsonOptions),
                "registry",
                DateTimeOffset.Now,
                context.Profile);
            return Result(
                RequiresRestart ? OptimizationResultStatus.RequiresRestart : OptimizationResultStatus.Applied,
                RequiresRestart
                    ? $"{Name} was applied. Restart Windows for it to take effect. The previous values were saved for Undo."
                    : $"{Name} was applied. The previous values were saved for Undo.",
                state);
        }, cancellationToken);

    public Task<OptimizationActionResult> RestoreAsync(
        OptimizationContext context,
        AppliedOptimizationState state,
        CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            List<SavedRegistryValue>? saved;
            try
            {
                saved = JsonSerializer.Deserialize<List<SavedRegistryValue>>(state.PreviousValue, JsonOptions);
            }
            catch (JsonException)
            {
                saved = null;
            }

            if (saved is null)
            {
                return Result(OptimizationResultStatus.Failed, "The saved values for Undo are unreadable, so nothing was changed.");
            }

            try
            {
                int skipped = RestoreValues(saved, force: false);
                AfterChange();
                string restart = RequiresRestart ? " Restart Windows for it to take effect." : string.Empty;
                return Result(
                    OptimizationResultStatus.Restored,
                    skipped == 0
                        ? $"{Name} was undone; the previous values are back.{restart}"
                        : $"{Name} was undone. {skipped} value(s) changed outside PC Analyzer were left as they are.{restart}");
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                return Result(OptimizationResultStatus.Failed, $"Windows refused to restore {Name}. Run PC Analyzer as administrator and try Undo again.");
            }
        }, cancellationToken);

    /// <summary>Returns how many values were skipped because someone else changed them.</summary>
    private int RestoreValues(IReadOnlyList<SavedRegistryValue> saved, bool force)
    {
        int skipped = 0;
        foreach (SavedRegistryValue value in saved)
        {
            RegistrySetting? setting = Settings.FirstOrDefault(candidate =>
                candidate.Hive == value.Hive
                && string.Equals(candidate.KeyPath, value.KeyPath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(candidate.ValueName, value.ValueName, StringComparison.OrdinalIgnoreCase));
            if (!force && setting is not null && !Matches(setting, Read(value.Hive, value.KeyPath, value.ValueName)))
            {
                skipped++;
                continue;
            }

            if (value.Data is null)
            {
                using RegistryKey? key = Open(value.Hive, value.KeyPath, writable: true, create: false);
                key?.DeleteValue(value.ValueName, false);
            }
            else
            {
                Write(value.Hive, value.KeyPath, value.ValueName, value.Kind, Decode(value.Kind, value.Data));
            }
        }

        return skipped;
    }

    private static bool Matches(RegistrySetting setting, (RegistryValueKind? Kind, string? Data) current) =>
        current.Data is not null && current.Data == Encode(setting.Kind, setting.Desired);

    public static (RegistryValueKind? Kind, string? Data) Read(RegistryHive hive, string keyPath, string valueName)
    {
        using RegistryKey? key = Open(hive, keyPath, writable: false, create: false);
        object? value = key?.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (key is null || value is null)
        {
            return (null, null);
        }

        RegistryValueKind kind = key.GetValueKind(valueName);
        return (kind, Encode(kind, value));
    }

    private static void Write(RegistryHive hive, string keyPath, string valueName, RegistryValueKind kind, object value)
    {
        using RegistryKey key = Open(hive, keyPath, writable: true, create: true)
            ?? throw new IOException($"Registry key {keyPath} could not be opened.");
        key.SetValue(valueName, value, kind);
    }

    private static RegistryKey? Open(RegistryHive hive, string keyPath, bool writable, bool create)
    {
        using RegistryKey root = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
        return create ? root.CreateSubKey(keyPath, writable) : root.OpenSubKey(keyPath, writable);
    }

    private static string Encode(RegistryValueKind kind, object value) => kind switch
    {
        RegistryValueKind.DWord => Convert.ToInt32(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        RegistryValueKind.QWord => Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        RegistryValueKind.Binary => Convert.ToHexString((byte[])value),
        RegistryValueKind.MultiString => string.Join('\n', (string[])value),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty
    };

    private static object Decode(RegistryValueKind kind, string data) => kind switch
    {
        RegistryValueKind.DWord => int.Parse(data, CultureInfo.InvariantCulture),
        RegistryValueKind.QWord => long.Parse(data, CultureInfo.InvariantCulture),
        RegistryValueKind.Binary => Convert.FromHexString(data),
        RegistryValueKind.MultiString => data.Split('\n'),
        _ => data
    };

    private OptimizationActionResult Result(
        OptimizationResultStatus status,
        string message,
        AppliedOptimizationState? state = null) =>
        new(Id, Name, RiskLevel, status, message, state);
}
