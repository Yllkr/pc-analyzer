using System.Runtime.InteropServices;

namespace PCAnalyzer.Optimization.Tweaks;

public sealed record RestorePointResult(bool Created, string Message);

/// <summary>
/// Creates a Windows System Restore point before Advanced tweaks through the native
/// SRSetRestorePoint API, which reports clear status codes. Needs administrator rights.
/// </summary>
public static class RestorePointService
{
    private const int BeginSystemChange = 100;
    private const int EndSystemChange = 101;
    private const int ModifySettings = 12;
    private const int ErrorAccessDenied = 5;
    private const int ErrorServiceDisabled = 1058;
    private const int ErrorTimeout = 1460;

    public static Task<RestorePointResult> CreateAsync(string description) =>
        Task.Run(() => Elevation.IsElevated
            ? Create(description)
            : new RestorePointResult(false, "Creating a restore point needs administrator rights."));

    /// <summary>Calls the API directly; callers normally use <see cref="CreateAsync"/>.</summary>
    public static RestorePointResult Create(string description)
    {
        try
        {
            var begin = new RestorePointInfo
            {
                EventType = BeginSystemChange,
                RestorePointType = ModifySettings,
                SequenceNumber = 0,
                Description = description.Length > 255 ? description[..255] : description
            };
            if (!SRSetRestorePointW(ref begin, out StateManagerStatus status))
            {
                return Failure(status.Status);
            }

            // Close the restore point right away; the snapshot was taken at BEGIN.
            var end = new RestorePointInfo
            {
                EventType = EndSystemChange,
                RestorePointType = ModifySettings,
                SequenceNumber = status.SequenceNumber,
                Description = string.Empty
            };
            SRSetRestorePointW(ref end, out _);
            return new RestorePointResult(true,
                "Restore point created (Windows may reuse a recent one if another was made in the last 24 hours).");
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return new RestorePointResult(false, "System Restore is not available on this edition of Windows.");
        }
    }

    private static RestorePointResult Failure(int status) => new(false, status switch
    {
        ErrorServiceDisabled =>
            "System Restore is turned off for drive C:. To turn it on: Start > \"Create a restore point\" > select C: > Configure > Turn on system protection.",
        ErrorAccessDenied => "Creating a restore point needs administrator rights.",
        ErrorTimeout => "Windows timed out while creating the restore point. Try again in a minute.",
        _ => $"Windows could not create a restore point (code {status})."
    });

    [StructLayout(LayoutKind.Sequential, Pack = 1, CharSet = CharSet.Unicode)]
    private struct RestorePointInfo
    {
        public int EventType;
        public int RestorePointType;
        public long SequenceNumber;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string Description;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct StateManagerStatus
    {
        public int Status;
        public long SequenceNumber;
    }

    [DllImport("srclient.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SRSetRestorePointW(ref RestorePointInfo restorePoint, out StateManagerStatus status);
}
