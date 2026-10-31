using System.Management;
using System.Runtime.InteropServices;

namespace PCAnalyzer.Optimization.Tweaks;

public sealed record RestorePointResult(bool Created, string Message);

/// <summary>Creates a Windows System Restore point before Advanced tweaks. Needs administrator rights.</summary>
public static class RestorePointService
{
    private const uint ModifySettings = 12;
    private const uint BeginSystemChange = 100;

    public static Task<RestorePointResult> CreateAsync(string description) =>
        Task.Run(() =>
        {
            if (!Elevation.IsElevated)
            {
                return new RestorePointResult(false, "Creating a restore point needs administrator rights.");
            }

            try
            {
                using var restore = new ManagementClass(new ManagementScope(@"\.\root\default"), new ManagementPath("SystemRestore"), null);
                using ManagementBaseObject parameters = restore.GetMethodParameters("CreateRestorePoint");
                parameters["Description"] = description;
                parameters["RestorePointType"] = ModifySettings;
                parameters["EventType"] = BeginSystemChange;
                using ManagementBaseObject output = restore.InvokeMethod("CreateRestorePoint", parameters, null);
                uint code = Convert.ToUInt32(output["ReturnValue"]);
                return code switch
                {
                    0 => new RestorePointResult(true,
                        "Restore point created (Windows skips it if another was made in the last 24 hours)."),
                    1058 => new RestorePointResult(false, "System Restore is turned off on this PC."),
                    _ => new RestorePointResult(false, $"Windows could not create a restore point (code {code}).")
                };
            }
            catch (Exception exception) when (exception is ManagementException or COMException or UnauthorizedAccessException)
            {
                return new RestorePointResult(false, $"System Restore is unavailable: {exception.Message}");
            }
        });
}
