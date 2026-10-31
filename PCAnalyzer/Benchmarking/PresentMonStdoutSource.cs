using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace PCAnalyzer.Benchmarking;

/// <summary>
/// Fallback live source: streams per-frame timings from a PresentMon helper process. Its
/// output arrives in buffered bursts, so frame times are rebuilt from the intervals.
/// </summary>
public sealed class PresentMonStdoutSource(string executablePath) : ILiveFrameSource
{
    public string Name => "PresentMon (helper process)";

    public string? UnavailableReason =>
        File.Exists(executablePath) && Path.GetFileName(executablePath).Contains("PresentMon", StringComparison.OrdinalIgnoreCase)
            ? null
            : "PresentMon console executable not found";

    public async Task RunAsync(int processId, Action<FrameEvent> onFrame, CancellationToken cancellationToken)
    {
        if (UnavailableReason is { } reason)
        {
            throw new FileNotFoundException(reason);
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
            "--process_id", processId.ToString(CultureInfo.InvariantCulture),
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
            double timestamp = 0;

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

                    // Present-to-present intervals, like RTSS and driver overlays. Displayed-frame
                    // intervals skip dropped frames and quantize to refresh, which made the live
                    // number jumpy; benchmarks still use displayed frames.
                    intervalIndex = PresentMonCsvReader.FindColumn(headers, "MsBetweenPresents");
                    if (intervalIndex < 0)
                    {
                        intervalIndex = PresentMonCsvReader.FindColumn(headers, "FrameTime");
                    }

                    if (intervalIndex < 0)
                    {
                        intervalIndex = PresentMonCsvReader.FindColumn(headers, "DisplayedTime");
                    }

                    if (intervalIndex < 0)
                    {
                        throw new InvalidDataException("PresentMon live output has no supported frame interval column.");
                    }

                    continue;
                }

                string[] fields = PresentMonCsvReader.SplitCsvLine(line);
                if (!PresentMonCsvReader.TryReadInt(fields, processIndex, out int rowProcessId)
                    || rowProcessId != processId
                    || !PresentMonCsvReader.TryReadInterval(fields, intervalIndex, out double milliseconds))
                {
                    continue;
                }

                timestamp += milliseconds;
                onFrame(new FrameEvent(timestamp, Stopwatch.GetTimestamp()));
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
