using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using PCAnalyzer.Benchmarking;
using PCAnalyzer.Models;
using PCAnalyzer.Services;

namespace PCAnalyzer.ViewModels;

/// <summary>
/// Live frame and hardware numbers for the selected game. Frames arrive on a background
/// thread; only the newest values are pushed to the UI at Render priority, and an update
/// that is already waiting is never queued twice, so the display cannot fall behind.
/// </summary>
public sealed class LiveMonitorViewModel : INotifyPropertyChanged
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan LatencyLogInterval = TimeSpan.FromSeconds(10);

    private readonly Dispatcher _dispatcher;
    private readonly IApplicationLogger _logger;
    private readonly LiveFrameStats _stats = new();
    private readonly HardwareTelemetryService _telemetryService = new();
    private int _framePending;
    private int _telemetryPending;
    private LiveTelemetry? _pendingTelemetry;
    private long _lastFpsPublish;
    private long _lastFrameSeen;
    private long _latencySumTicks;
    private long _latencyMaxTicks;
    private int _latencyCount;
    private long _latencyWindowStart = Stopwatch.GetTimestamp();
    private string _activeSource = string.Empty;

    private FpsRefreshMode _refreshMode;
    private double? _fps;
    private double? _onePercentLow;
    private double? _frametime;
    private double[] _frametimes = [];
    private LiveTelemetry? _telemetry;
    private string _sourceDisplay = "Not running";
    private string _latencyDisplay = string.Empty;

    public LiveMonitorViewModel(Dispatcher dispatcher, IApplicationLogger logger, FpsRefreshMode refreshMode)
    {
        _dispatcher = dispatcher;
        _logger = logger;
        _refreshMode = refreshMode;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised on the UI thread after each frame update (used by the overlay).</summary>
    public event Action? FrameUpdated;

    /// <summary>Raised on the UI thread after each hardware sample.</summary>
    public event Action? TelemetryUpdated;

    public Action<FpsRefreshMode>? RefreshModeChanged { get; set; }

    public IReadOnlyList<FpsRefreshMode> RefreshModes => Enum.GetValues<FpsRefreshMode>();

    public FpsRefreshMode RefreshMode
    {
        get => _refreshMode;
        set
        {
            if (SetField(ref _refreshMode, value))
            {
                RefreshModeChanged?.Invoke(value);
            }
        }
    }

    public double? Fps
    {
        get => _fps;
        private set
        {
            if (SetField(ref _fps, value))
            {
                OnPropertyChanged(nameof(FpsDisplay));
            }
        }
    }

    public double? OnePercentLow
    {
        get => _onePercentLow;
        private set
        {
            if (SetField(ref _onePercentLow, value))
            {
                OnPropertyChanged(nameof(OnePercentLowDisplay));
            }
        }
    }

    public double? Frametime
    {
        get => _frametime;
        private set
        {
            if (SetField(ref _frametime, value))
            {
                OnPropertyChanged(nameof(FrametimeDisplay));
            }
        }
    }

    public double[] Frametimes
    {
        get => _frametimes;
        private set => SetField(ref _frametimes, value);
    }

    public LiveTelemetry? Telemetry
    {
        get => _telemetry;
        private set
        {
            if (SetField(ref _telemetry, value))
            {
                OnPropertyChanged(nameof(CpuDisplay));
                OnPropertyChanged(nameof(GpuDisplay));
                OnPropertyChanged(nameof(CpuTempDisplay));
                OnPropertyChanged(nameof(GpuTempDisplay));
                OnPropertyChanged(nameof(RamDisplay));
                OnPropertyChanged(nameof(GameRamDisplay));
                OnPropertyChanged(nameof(GameVramDisplay));
            }
        }
    }

    public string FpsDisplay => Fps is { } fps ? fps.ToString("F0", CultureInfo.InvariantCulture) : "—";
    public string OnePercentLowDisplay => OnePercentLow is { } low ? $"{low:F0}" : "N/A";
    public string FrametimeDisplay => Frametime is { } ms ? $"{ms:F1} ms" : "N/A";
    public string CpuDisplay => Percent(Telemetry?.CpuPercent);
    public string GpuDisplay => Percent(Telemetry?.GpuPercent);
    public string CpuTempDisplay => Celsius(Telemetry?.CpuTempCelsius);
    public string GpuTempDisplay => Celsius(Telemetry?.GpuTempCelsius);
    public string RamDisplay => Telemetry is { RamUsedBytes: { } used, RamTotalBytes: { } total }
        ? $"{ByteSizeFormatter.Format(used)} / {ByteSizeFormatter.Format(total)}"
        : "N/A";
    public string GameRamDisplay => Telemetry?.GameRamBytes is { } bytes ? ByteSizeFormatter.Format(bytes) : "N/A";
    public string GameVramDisplay => Telemetry?.GameVramBytes is { } bytes ? ByteSizeFormatter.Format(bytes) : "N/A";

    public string SourceDisplay
    {
        get => _sourceDisplay;
        private set => SetField(ref _sourceDisplay, value);
    }

    public string LatencyDisplay
    {
        get => _latencyDisplay;
        private set => SetField(ref _latencyDisplay, value);
    }

    public string ActiveSource => _activeSource;

    /// <summary>Runs until canceled: the best available frame source plus 500 ms hardware counters.</summary>
    public async Task RunAsync(
        int processId,
        string presentMonPath,
        Action<string> onStatus,
        CancellationToken cancellationToken)
    {
        Clear();
        var selector = new LiveFrameSourceSelector(
            [new EtwPresentSource(), new PresentMonStdoutSource(presentMonPath)],
            TimeSpan.FromSeconds(4));
        Task telemetry = _telemetryService.RunAsync(() => processId, OnTelemetry, cancellationToken);
        try
        {
            await selector.RunAsync(
                processId,
                OnFrame,
                status => _dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
                {
                    _activeSource = status.SourceName;
                    SourceDisplay = $"{status.SourceName} · {status.Detail}";
                    onStatus(status.SourceName);
                }),
                cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            try
            {
                await telemetry.ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
            }

            SourceDisplay = "Not running";
        }
    }

    public void Clear()
    {
        _stats.Reset();
        Fps = null;
        OnePercentLow = null;
        Frametime = null;
        Frametimes = [];
        Telemetry = null;
        LatencyDisplay = string.Empty;
        _lastFrameSeen = 0;
        FrameUpdated?.Invoke();
    }

    private void OnFrame(FrameEvent frame)
    {
        _stats.Add(frame);
        if (Interlocked.Exchange(ref _framePending, 1) == 0)
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Render, PublishFrame);
        }
    }

    private void PublishFrame()
    {
        Volatile.Write(ref _framePending, 0);
        long now = Stopwatch.GetTimestamp();
        LiveFrameSnapshot snapshot = _stats.Snapshot(LiveFrameStats.RefreshInterval(RefreshMode));
        Frametime = snapshot.FrametimeMs;
        Frametimes = snapshot.RecentFrametimes;
        if (Fps is null || Stopwatch.GetElapsedTime(_lastFpsPublish, now) >= LiveFrameStats.RefreshInterval(RefreshMode))
        {
            Fps = snapshot.Fps;
            OnePercentLow = snapshot.OnePercentLowFps;
            _lastFpsPublish = now;
        }

        _lastFrameSeen = now;
        FrameUpdated?.Invoke();
        RecordLatency(Stopwatch.GetTimestamp() - snapshot.LatestReceivedTicks);
    }

    private void OnTelemetry(LiveTelemetry sample)
    {
        Volatile.Write(ref _pendingTelemetry, sample);
        if (Interlocked.Exchange(ref _telemetryPending, 1) == 0)
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Render, PublishTelemetry);
        }
    }

    private void PublishTelemetry()
    {
        Volatile.Write(ref _telemetryPending, 0);
        Telemetry = Volatile.Read(ref _pendingTelemetry);
        if (_lastFrameSeen != 0 && Stopwatch.GetElapsedTime(_lastFrameSeen) > StaleAfter && Fps is not null)
        {
            // The game stopped presenting (menu pause, alt-tab, loading); never show a frozen number.
            Fps = null;
            Frametime = null;
            FrameUpdated?.Invoke();
        }

        TelemetryUpdated?.Invoke();
    }

    /// <summary>Present → overlay updated, in Stopwatch ticks. Summarized every 10 seconds.</summary>
    private void RecordLatency(long ticks)
    {
        if (ticks < 0)
        {
            return;
        }

        _latencySumTicks += ticks;
        _latencyMaxTicks = Math.Max(_latencyMaxTicks, ticks);
        _latencyCount++;
        if (Stopwatch.GetElapsedTime(_latencyWindowStart) < LatencyLogInterval)
        {
            return;
        }

        double average = _latencySumTicks * 1000.0 / Stopwatch.Frequency / _latencyCount;
        double maximum = _latencyMaxTicks * 1000.0 / Stopwatch.Frequency;
        LatencyDisplay = $"Present → overlay: {average:F0} ms average, {maximum:F0} ms max";
        string line = $"Source={_activeSource};AvgMs={average:F1};MaxMs={maximum:F1};Updates={_latencyCount}";
        Debug.WriteLine($"live_latency {line}");
        _ = _logger.LogAsync("DEBUG", "live_latency", line);
        _latencySumTicks = 0;
        _latencyMaxTicks = 0;
        _latencyCount = 0;
        _latencyWindowStart = Stopwatch.GetTimestamp();
    }

    private static string Percent(double? value) => value is { } percent ? $"{percent:F0}%" : "N/A";

    private static string Celsius(double? value) => value is { } celsius ? $"{celsius:F0} °C" : "N/A";

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
