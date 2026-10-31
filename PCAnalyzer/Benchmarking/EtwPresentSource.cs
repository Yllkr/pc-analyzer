using System.Diagnostics;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;

namespace PCAnalyzer.Benchmarking;

/// <summary>
/// Reads present events for one process straight from Windows ETW, the same providers
/// PresentMon uses, with no helper process and no CSV in between. Events are filtered by
/// process and event ID inside Windows, and the session is flushed every few milliseconds,
/// so a frame reaches PC Analyzer within a few tens of milliseconds of being presented.
/// Needs administrator rights or membership in the Performance Log Users group.
/// </summary>
public sealed class EtwPresentSource : ILiveFrameSource
{
    public const string SessionName = "PCAnalyzerLiveEtw";

    private static readonly Guid DxgiProvider = new("ca11c036-0102-4a2d-a6ad-f03cfed5d3c9");
    private static readonly Guid D3D9Provider = new("783aca0a-790e-4d7f-8451-aa850511c6b9");
    private static readonly Guid DxgKrnlProvider = new("802ec45a-1e99-4b83-9920-87c98277ba9d");

    private const int DxgiPresentStart = 42;
    private const int DxgiPresentMultiplaneOverlayStart = 55;
    private const int D3D9PresentStart = 1;
    private const int DxgKrnlPresentInfo = 184;

    /// <summary>How often buffered events are pushed to us. ETW's default is a full second.</summary>
    private static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(15);

    /// <summary>A lower-priority provider is ignored while a higher one reported within this time.</summary>
    private const double ProviderHoldMs = 500;

    public string Name => "ETW (direct)";

    public string? UnavailableReason => TraceEventSession.IsElevated() == true || IsPerformanceLogUser()
        ? null
        : "needs administrator rights or the Performance Log Users group";

    public Task RunAsync(int processId, Action<FrameEvent> onFrame, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                Run(processId, onFrame, cancellationToken);
                if (cancellationToken.IsCancellationRequested)
                {
                    completion.TrySetCanceled(cancellationToken);
                }
                else
                {
                    completion.TrySetResult();
                }
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        })
        {
            IsBackground = true,
            Name = "PCAnalyzer ETW frames",
            Priority = ThreadPriority.AboveNormal
        };
        thread.Start();
        return completion.Task;
    }

    private static void Run(int processId, Action<FrameEvent> onFrame, CancellationToken cancellationToken)
    {
        // A session left behind by a crashed copy is reclaimed by name.
        using var session = new TraceEventSession(SessionName)
        {
            StopOnDispose = true,
            BufferSizeMB = 4,
            BufferQuantumKB = 16
        };

        var options = new TraceEventProviderOptions { ProcessIDFilter = [processId] };
        Enable(session, DxgiProvider, [DxgiPresentStart, DxgiPresentMultiplaneOverlayStart], options);
        Enable(session, D3D9Provider, [D3D9PresentStart], options);
        Enable(session, DxgKrnlProvider, [DxgKrnlPresentInfo], options);

        // Priority 0 = DXGI, 1 = D3D9, 2 = DxgKrnl (Vulkan/OpenGL and anything else).
        var lastSeen = new double[3] { double.MinValue, double.MinValue, double.MinValue };
        session.Source.AllEvents += data =>
        {
            if (data.ProcessID != processId)
            {
                return;
            }

            int priority = data.ProviderGuid == DxgiProvider && (int)data.ID is DxgiPresentStart or DxgiPresentMultiplaneOverlayStart ? 0
                : data.ProviderGuid == D3D9Provider && (int)data.ID == D3D9PresentStart ? 1
                : data.ProviderGuid == DxgKrnlProvider && (int)data.ID == DxgKrnlPresentInfo ? 2
                : -1;
            if (priority < 0)
            {
                return;
            }

            double timestamp = data.TimeStampRelativeMSec;
            lastSeen[priority] = timestamp;
            // DXGI games also produce DxgKrnl events for the same frame; count each frame once.
            for (int higher = 0; higher < priority; higher++)
            {
                if (timestamp - lastSeen[higher] < ProviderHoldMs)
                {
                    return;
                }
            }

            // Convert the event's own time to Stopwatch ticks so end-to-end latency can be measured.
            long now = Stopwatch.GetTimestamp();
            long presented = now - (long)((DateTime.Now - data.TimeStamp).TotalSeconds * Stopwatch.Frequency);
            onFrame(new FrameEvent(timestamp, Math.Min(presented, now)));
        };

        using var flusher = new Timer(_ =>
        {
            try
            {
                session.Flush();
            }
            catch (Exception)
            {
                // The session is stopping.
            }
        }, null, FlushInterval, FlushInterval);
        using CancellationTokenRegistration stop = cancellationToken.Register(() => session.Source.StopProcessing());

        session.Source.Process();
    }

    private static void Enable(TraceEventSession session, Guid provider, IList<int> eventIds, TraceEventProviderOptions baseOptions)
    {
        var options = new TraceEventProviderOptions
        {
            ProcessIDFilter = baseOptions.ProcessIDFilter,
            EventIDsToEnable = eventIds
        };
        session.EnableProvider(provider, TraceEventLevel.Informational, ulong.MaxValue, options);
    }

    private static bool IsPerformanceLogUser()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            // S-1-5-32-559 is the built-in Performance Log Users group.
            return identity.Groups?.Any(group => group.Value == "S-1-5-32-559") == true;
        }
        catch (System.Security.SecurityException)
        {
            return false;
        }
    }
}
