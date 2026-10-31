using System.Diagnostics;
using System.IO;
using PCAnalyzer.Models;

namespace PCAnalyzer.Benchmarking;

public sealed class PresentMonCaptureService(PresentMonCsvReader csvReader)
{
    public const int CaptureSeconds = 30;

    // Fixed names let a new helper reclaim a trace session orphaned by a killed one.
    // Random names leaked one ETW session per kill until PresentMon received no frames.
    public const string CaptureSessionName = "PCAnalyzerCapture";
    public const string LiveSessionName = "PCAnalyzerLive";

    public static bool IsEligibleTarget(ProcessInfo target) =>
        target.Id > 0
        && target.Id != Environment.ProcessId
        && target.Category is not ProcessCategory.WindowsSystem
            and not ProcessCategory.DriverOrHardware
        && (!target.IsProtected || target.Category == ProcessCategory.Game);

    private const long LauncherStubMaxBytes = 100L * 1024 * 1024;

    /// <summary>
    /// Drops small launcher stubs that share a name with the process that actually renders,
    /// e.g. an 8 MB HogwartsLegacy.exe that starts the 10 GB HogwartsLegacy.exe. A stub
    /// presents no frames, so capturing it always fails. Same-named processes of similar
    /// size (two real game instances) are all kept.
    /// </summary>
    public static IEnumerable<ProcessInfo> ExcludeLauncherStubs(IReadOnlyCollection<ProcessInfo> targets)
    {
        Dictionary<string, long> largestByName = targets
            .GroupBy(process => process.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group.Max(process => process.WorkingSetBytes),
                StringComparer.OrdinalIgnoreCase);

        return targets.Where(process =>
        {
            long largest = largestByName[process.Name];
            bool isStub = process.WorkingSetBytes < LauncherStubMaxBytes
                && process.WorkingSetBytes * 10 < largest;
            return !isStub;
        });
    }

    public static string? FindInstalledExecutable()
    {
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string[] candidates =
        [
            Path.Combine(programFiles, "AMD", "CNext", "CNext", "PresentMon-x64.exe"),
            Path.Combine(programFiles, "NVIDIA Corporation", "FrameViewSDK", "bin", "PresentMon_x64.exe")
        ];

        return candidates.FirstOrDefault(File.Exists);
    }

    public async Task<BenchmarkRun> CaptureAsync(
        string executablePath,
        ProcessInfo target,
        BenchmarkStage stage,
        PerformanceMode appliedProfile,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(executablePath)
            || !Path.GetFileName(executablePath).Contains("PresentMon", StringComparison.OrdinalIgnoreCase))
        {
            throw new FileNotFoundException("Select a PresentMon console executable before capturing frames.");
        }

        if (!IsEligibleTarget(target))
        {
            throw new InvalidOperationException("Select a running, non-system game process for the capture.");
        }

        using (Process targetProcess = Process.GetProcessById(target.Id))
        {
            if (!string.Equals(targetProcess.ProcessName, target.Name, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The selected process changed. Refresh the scan and select the game again.");
            }
        }

        string captureDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PCAnalyzer",
            "Captures");
        Directory.CreateDirectory(captureDirectory);
        string capturePath = Path.Combine(captureDirectory, $"capture-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.csv");

        var startInfo = new ProcessStartInfo
        {
            FileName = Path.GetFullPath(executablePath),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = captureDirectory
        };
        string[] arguments =
        [
            "--process_id", target.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--output_file", capturePath,
            "--timed", CaptureSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--terminate_after_timed",
            "--no_console_stats",
            "--stop_existing_session",
            "--session_name", CaptureSessionName
        ];
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        cancellationToken.ThrowIfCancellationRequested();
        using Process? captureProcess = Process.Start(startInfo);
        if (captureProcess is null)
        {
            throw new InvalidOperationException("PresentMon could not start.");
        }

        Task<string> outputTask = captureProcess.StandardOutput.ReadToEndAsync();
        Task<string> errorTask = captureProcess.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(CaptureSeconds + 30));
        Task captureExit = captureProcess.WaitForExitAsync(timeout.Token);
        // Clocks and temperatures are sampled alongside the frames to spot thermal throttling.
        Task<ThermalAssessment> thermalTask = new ThermalMonitor().MonitorAsync(captureExit, CancellationToken.None);

        try
        {
            await captureExit.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // This is only the PresentMon process started for this capture; the game is never touched.
            if (!captureProcess.HasExited)
            {
                captureProcess.Kill(entireProcessTree: false);
                await captureProcess.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                await StopSessionAsync(executablePath, CaptureSessionName).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("PresentMon did not finish the timed capture.");
        }

        ThermalAssessment thermal = await thermalTask.ConfigureAwait(false);

        string output = await outputTask.ConfigureAwait(false);
        string error = await errorTask.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        if (captureProcess.ExitCode != 0)
        {
            string detail = (error + Environment.NewLine + output).Trim();
            if (detail.Contains("access denied", StringComparison.OrdinalIgnoreCase))
            {
                throw new UnauthorizedAccessException(
                    "PresentMon could not access the tracing session. This account may need Performance Log Users permission.");
            }

            throw new InvalidOperationException(
                $"PresentMon exited with code {captureProcess.ExitCode}. {FirstLine(detail)}");
        }

        if (!File.Exists(capturePath))
        {
            throw new InvalidDataException("PresentMon completed without writing a frame capture.");
        }

        FrameMetrics metrics = await csvReader.ReadAsync(capturePath, target.Id, cancellationToken)
            .ConfigureAwait(false);
        if (metrics.MeasuredSeconds < CaptureSeconds * 0.8)
        {
            throw new InvalidDataException(
                "The game rendered for too little of the capture period. Keep the same scene visible for the full 30 seconds and try again.");
        }

        return new BenchmarkRun(
            stage,
            target.Name + ".exe",
            target.Id,
            DateTimeOffset.Now,
            CaptureSeconds,
            appliedProfile,
            metrics,
            capturePath,
            thermal);
    }

    /// <summary>
    /// Stops a trace session left behind when a PresentMon helper was killed before it could clean up.
    /// </summary>
    public static async Task StopSessionAsync(string executablePath, string sessionName)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Path.GetFullPath(executablePath),
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("--terminate_existing_session");
        startInfo.ArgumentList.Add("--session_name");
        startInfo.ArgumentList.Add(sessionName);

        try
        {
            using Process? stopProcess = Process.Start(startInfo);
            if (stopProcess is null)
            {
                return;
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await stopProcess.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                stopProcess.Kill(entireProcessTree: false);
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Best effort: the next helper's --stop_existing_session reclaims the session.
        }
    }

    private static string FirstLine(string text)
    {
        string line = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault() ?? "See PresentMon output for details.";
        return line.Length > 240 ? line[..240] : line;
    }
}
