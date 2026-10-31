using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.ServiceProcess;
using Microsoft.Win32;

namespace PCAnalyzer.Services;

/// <summary>A service's exact configuration, captured so it can be put back unchanged.</summary>
public sealed record ServiceSnapshot(string Name, int StartType, bool DelayedAutoStart, bool WasRunning);

/// <summary>Reads, stops, starts, and reconfigures Windows services. Changing them needs administrator rights.</summary>
public static class WindowsServiceControl
{
    public const int AutomaticStart = 2;
    public const int ManualStart = 3;
    public const int DisabledStart = 4;

    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(20);

    public static ServiceSnapshot? Capture(string name)
    {
        using RegistryKey? key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}");
        if (key?.GetValue("Start") is not int start)
        {
            return null;
        }

        bool delayed = key.GetValue("DelayedAutostart") is 1;
        try
        {
            using var controller = new ServiceController(name);
            return new ServiceSnapshot(name, start, delayed, controller.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    public static bool IsRunning(string name)
    {
        try
        {
            using var controller = new ServiceController(name);
            return controller.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    public static void Stop(string name)
    {
        using var controller = new ServiceController(name);
        controller.Refresh();
        if (controller.Status is ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending)
        {
            return;
        }

        if (!controller.CanStop)
        {
            throw new InvalidOperationException($"{name} cannot be stopped right now.");
        }

        controller.Stop();
        controller.WaitForStatus(ServiceControllerStatus.Stopped, WaitLimit);
    }

    public static void Start(string name)
    {
        using var controller = new ServiceController(name);
        controller.Refresh();
        if (controller.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending)
        {
            return;
        }

        controller.Start();
        controller.WaitForStatus(ServiceControllerStatus.Running, WaitLimit);
    }

    public static void SetStartType(string name, int startType, bool delayedAutoStart)
    {
        string mode = startType switch
        {
            AutomaticStart when delayedAutoStart => "delayed-auto",
            AutomaticStart => "auto",
            ManualStart => "demand",
            DisabledStart => "disabled",
            0 => "boot",
            1 => "system",
            _ => throw new ArgumentOutOfRangeException(nameof(startType))
        };
        RunServiceConfig(name, mode);
    }

    /// <summary>Puts a captured service back exactly: start type, delayed flag, and running state.</summary>
    public static void Restore(ServiceSnapshot snapshot)
    {
        SetStartType(snapshot.Name, snapshot.StartType, snapshot.DelayedAutoStart);
        if (snapshot.WasRunning)
        {
            Start(snapshot.Name);
        }
    }

    private static void RunServiceConfig(string name, string mode)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "sc.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("config");
        startInfo.ArgumentList.Add(name);
        startInfo.ArgumentList.Add("start=");
        startInfo.ArgumentList.Add(mode);

        using Process process = Process.Start(startInfo) ?? throw new Win32Exception("sc.exe could not start.");
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                process.ExitCode == 5
                    ? $"Changing {name} needs administrator rights."
                    : $"Windows refused to reconfigure {name}: {output.Trim()}");
        }
    }
}
