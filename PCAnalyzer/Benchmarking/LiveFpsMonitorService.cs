using System.Diagnostics;
using System.Globalization;
using System.IO;
using PCAnalyzer.Models;

namespace PCAnalyzer.Benchmarking;

public sealed record LiveFpsSample(double Fps, string Basis, DateTimeOffset ReceivedAt);

/// <summary>Streams per-frame timings from a PresentMon process owned by PCAnalyzer.</summary>
public sealed class LiveFpsMonitorService
{
    public async Task RunAsync(
        string executablePath,
        ProcessInfo target,
        IProgress<LiveFpsSample> progress,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(executablePath)
            || !Path.GetFileName(executablePath).Contains("PresentMon", StringComparison.OrdinalIgnoreCase))
        {
            throw new FileNotFoundException("Select a PresentMon console executable to show live FPS.");
        }

        if (!PresentMonCaptureService.IsEligibleTarget(target))
        {
            throw new InvalidOperationException("Select a running game process to show live FPS.");
        }

        using (Process targetProcess = Process.GetProcessById(target.Id))
        {
            if (!string.Equals(targetProcess.ProcessName, target.Name, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The selected process changed. Refresh and select it again.");
            }
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = Path.GetFullPath(executablePath),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        string[] arguments =
        [
            "--process_id", target.Id.ToString(CultureInfo.InvariantCulture),
            "--output_stdout",
            "--no_console_stats",
            "--no_track_gpu",
            "--no_track_input",
            "--terminate_on_proc_exit",
            "--stop_existing_session",
            "--session_name", PresentMonCaptureService.LiveSessionName
        ];
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        cancellationToken.ThrowIfCancellationRequested();
        using Process? monitorProcess = Process.Start(startInfo);
        if (monitorProcess is null)
        {
            throw new InvalidOperationException("PresentMon could not start live monitoring.");
        }

        Task<string> errorTask = monitorProcess.StandardError.ReadToEndAsync();
        try
        {
            int processIndex = -1;
            int intervalIndex = -1;
            string basis = string.Empty;
            var intervals = new Queue<(DateTimeOffset At, double Milliseconds)>();
            DateTimeOffset lastReport = DateTimeOffset.MinValue;

            while (await monitorProcess.StandardOutput.ReadLineAsync(cancellationToken)
                .ConfigureAwait(false) is { } line)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (processIndex < 0)
                {
                    string[] headers = PresentMonCsvReader.SplitCsvLine(line);
                    processIndex = PresentMonCsvReader.FindColumn(headers, "ProcessID");
                    if (processIndex < 0)
                    {
                        continue;
                    }

                    intervalIndex = PresentMonCsvReader.FindColumn(headers, "DisplayedTime");
                    if (intervalIndex < 0)
                    {
                        intervalIndex = PresentMonCsvReader.FindColumn(headers, "MsBetweenDisplayChange");
                    }

                    basis = "Displayed frames";
                    if (intervalIndex < 0)
                    {
                        intervalIndex = PresentMonCsvReader.FindColumn(headers, "MsBetweenPresents");
                        basis = "Presented frames";
                    }

                    if (intervalIndex < 0)
                    {
                        intervalIndex = PresentMonCsvReader.FindColumn(headers, "FrameTime");
                        basis = "CPU frames";
                    }

                    if (intervalIndex < 0)
                    {
                        throw new InvalidDataException("PresentMon live output has no supported frame interval column.");
                    }

                    continue;
                }

                string[] fields = PresentMonCsvReader.SplitCsvLine(line);
                if (!PresentMonCsvReader.TryReadInt(fields, processIndex, out int processId)
                    || processId != target.Id
                    || !PresentMonCsvReader.TryReadInterval(fields, intervalIndex, out double milliseconds))
                {
                    continue;
                }

                DateTimeOffset now = DateTimeOffset.UtcNow;
                intervals.Enqueue((now, milliseconds));
                while (intervals.Count > 0 && now - intervals.Peek().At > TimeSpan.FromSeconds(2))
                {
                    intervals.Dequeue();
                }

                if (intervals.Count >= 10 && now - lastReport >= TimeSpan.FromSeconds(1))
                {
                    double averageInterval = intervals.Average(item => item.Milliseconds);
                    progress.Report(new LiveFpsSample(1000 / averageInterval, basis, now));
                    lastReport = now;
                }
            }

            await monitorProcess.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            string error = await errorTask.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (monitorProcess.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"PresentMon live monitoring stopped (code {monitorProcess.ExitCode}). {FirstLine(error)}");
            }

            if (processIndex < 0)
            {
                throw new InvalidDataException("PresentMon did not emit a live frame CSV header.");
            }
        }
        finally
        {
            // Never terminate the game; only the PresentMon helper started above.
            if (!monitorProcess.HasExited)
            {
                try
                {
                    monitorProcess.Kill(entireProcessTree: false);
                    await monitorProcess.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is InvalidOperationException
                    or System.ComponentModel.Win32Exception)
                {
                    // The helper exited between HasExited and Kill.
                }

                // A killed helper cannot close its ETW session, so close it here.
                await PresentMonCaptureService.StopSessionAsync(
                        executablePath,
                        PresentMonCaptureService.LiveSessionName)
                    .ConfigureAwait(false);
            }
        }
    }

    private static string FirstLine(string text) =>
        text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()
            ?? "No details were returned.";
}
