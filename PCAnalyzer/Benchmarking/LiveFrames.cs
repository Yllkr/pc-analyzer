using System.Diagnostics;

namespace PCAnalyzer.Benchmarking;

/// <summary>How often the live FPS number refreshes. Frametime and the graph update every frame.</summary>
public enum FpsRefreshMode
{
    Instant,
    Fast,
    Smooth
}

/// <summary>
/// One presented frame. TimestampMs is the frame's own time (ETW QPC or a running sum of
/// intervals); ReceivedTicks is the Stopwatch time it was presented, or received when unknown.
/// </summary>
public readonly record struct FrameEvent(double TimestampMs, long ReceivedTicks);

/// <summary>A consistent copy of the live numbers, taken under the stats lock.</summary>
public sealed record LiveFrameSnapshot(
    double? Fps,
    double? FrametimeMs,
    double? OnePercentLowFps,
    double[] RecentFrametimes,
    long FrameCount,
    long LatestReceivedTicks,
    double LatestTimestampMs);

/// <summary>
/// Live frame statistics computed only from frame timestamps, never from arrival times, so
/// bursts of buffered events give the same answer as evenly spaced ones.
/// Written by the frame-source thread, read by the UI; every member is thread-safe.
/// </summary>
public sealed class LiveFrameStats
{
    /// <summary>Rolling window for the 1% low.</summary>
    public const double LowWindowMs = 8000;

    /// <summary>Frametimes kept for the overlay graph.</summary>
    public const int GraphLength = 180;

    /// <summary>Gaps longer than this are a pause (alt-tab, loading), not a frame.</summary>
    public const double MaxFrameMs = 1000;

    private readonly object _sync = new();
    private readonly Queue<(double Timestamp, double Interval)> _frames = new();
    private readonly double[] _graph = new double[GraphLength];
    private int _graphNext;
    private int _graphCount;
    private double? _lastTimestamp;
    private double? _lastInterval;
    private long _frameCount;
    private long _latestReceived;
    private double? _cachedLow;
    private double _lowComputedAt;

    private const double LowRecomputeMs = 250;

    public static TimeSpan RefreshInterval(FpsRefreshMode mode) => mode switch
    {
        FpsRefreshMode.Fast => TimeSpan.FromMilliseconds(250),
        FpsRefreshMode.Smooth => TimeSpan.FromMilliseconds(500),
        _ => TimeSpan.FromMilliseconds(100)
    };

    public void Add(FrameEvent frame)
    {
        lock (_sync)
        {
            _latestReceived = frame.ReceivedTicks;
            if (_lastTimestamp is { } previous)
            {
                double interval = frame.TimestampMs - previous;
                if (interval <= 0)
                {
                    return;
                }

                _lastTimestamp = frame.TimestampMs;
                if (interval > MaxFrameMs)
                {
                    return;
                }

                _lastInterval = interval;
                _frameCount++;
                _frames.Enqueue((frame.TimestampMs, interval));
                while (_frames.Count > 0 && frame.TimestampMs - _frames.Peek().Timestamp > LowWindowMs)
                {
                    _frames.Dequeue();
                }

                _graph[_graphNext] = interval;
                _graphNext = (_graphNext + 1) % GraphLength;
                _graphCount = Math.Min(_graphCount + 1, GraphLength);
            }
            else
            {
                _lastTimestamp = frame.TimestampMs;
            }
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _frames.Clear();
            _graphNext = 0;
            _graphCount = 0;
            _lastTimestamp = null;
            _lastInterval = null;
            _frameCount = 0;
            _cachedLow = null;
        }
    }

    /// <summary>
    /// FPS over the frames inside <paramref name="window"/> before the newest frame, measured
    /// on frame timestamps. At low frame rates the window stretches to cover at least 3 frames.
    /// </summary>
    public LiveFrameSnapshot Snapshot(TimeSpan window)
    {
        lock (_sync)
        {
            double? fps = null;
            if (_frames.Count > 0)
            {
                double newest = _frames.Last().Timestamp;
                double span = 0;
                int count = 0;
                foreach ((double timestamp, double interval) in _frames.Reverse())
                {
                    if (newest - timestamp >= window.TotalMilliseconds && count >= 3)
                    {
                        break;
                    }

                    span += interval;
                    count++;
                }

                fps = span > 0 ? count * 1000 / span : null;
            }

            // Sorting seconds of frames on every frame would cost real CPU; 4 times a second is plenty.
            double newestTimestamp = _lastTimestamp ?? 0;
            if (_frames.Count < 20)
            {
                _cachedLow = null;
            }
            else if (_cachedLow is null || newestTimestamp - _lowComputedAt >= LowRecomputeMs || newestTimestamp < _lowComputedAt)
            {
                double[] sorted = _frames.Select(frame => frame.Interval).Order().ToArray();
                double p99 = sorted[(int)Math.Ceiling(sorted.Length * 0.99) - 1];
                _cachedLow = 1000 / p99;
                _lowComputedAt = newestTimestamp;
            }

            double? low = _cachedLow;

            var graph = new double[_graphCount];
            for (int index = 0; index < _graphCount; index++)
            {
                graph[index] = _graph[(_graphNext - _graphCount + index + GraphLength) % GraphLength];
            }

            return new LiveFrameSnapshot(fps, _lastInterval, low, graph, _frameCount, _latestReceived, _lastTimestamp ?? 0);
        }
    }
}

/// <summary>A live stream of presented frames for one process.</summary>
public interface ILiveFrameSource
{
    string Name { get; }

    /// <summary>Why this source cannot run here, or null when it may be tried.</summary>
    string? UnavailableReason { get; }

    /// <summary>Streams frames until canceled. Throws when the source cannot run.</summary>
    Task RunAsync(int processId, Action<FrameEvent> onFrame, CancellationToken cancellationToken);
}

public sealed record LiveSourceStatus(string SourceName, string Detail);

/// <summary>
/// Tries frame sources in order and settles on the first that delivers frames. A source that
/// throws, or that delivers nothing within the first-frame timeout while a later source exists,
/// is replaced by the next one.
/// </summary>
public sealed class LiveFrameSourceSelector(IReadOnlyList<ILiveFrameSource> sources, TimeSpan firstFrameTimeout)
{
    public async Task RunAsync(
        int processId,
        Action<FrameEvent> onFrame,
        Action<LiveSourceStatus> onStatus,
        CancellationToken cancellationToken)
    {
        var skipped = new List<string>();
        for (int index = 0; index < sources.Count; index++)
        {
            ILiveFrameSource source = sources[index];
            bool isLast = index == sources.Count - 1;
            if (source.UnavailableReason is { } reason)
            {
                skipped.Add($"{source.Name}: {reason}");
                continue;
            }

            onStatus(new LiveSourceStatus(source.Name, Describe("Starting", skipped)));
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            int framesSeen = 0;
            Task run = source.RunAsync(
                processId,
                frame =>
                {
                    if (Interlocked.Increment(ref framesSeen) == 1)
                    {
                        onStatus(new LiveSourceStatus(source.Name, Describe("Active", skipped)));
                    }

                    onFrame(frame);
                },
                attempt.Token);

            if (!isLast)
            {
                Task first = await Task.WhenAny(run, Task.Delay(firstFrameTimeout, cancellationToken)).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (first != run && Volatile.Read(ref framesSeen) == 0)
                {
                    attempt.Cancel();
                    await IgnoreFailure(run).ConfigureAwait(false);
                    skipped.Add($"{source.Name}: no frames within {firstFrameTimeout.TotalSeconds:F0} s");
                    continue;
                }
            }

            try
            {
                await run.ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (!isLast && Volatile.Read(ref framesSeen) == 0)
            {
                skipped.Add($"{source.Name}: {exception.Message}");
            }
        }

        throw new InvalidOperationException(skipped.Count > 0
            ? $"No live frame source could start. {string.Join(" · ", skipped)}"
            : "No live frame source is configured.");
    }

    private static string Describe(string state, List<string> skipped) =>
        skipped.Count == 0 ? state : $"{state} (fallback after {string.Join(" · ", skipped)})";

    private static async Task IgnoreFailure(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The abandoned source's own error no longer matters.
        }
    }

    public static long Now => Stopwatch.GetTimestamp();
}
