using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Threading;
using PCAnalyzer.Benchmarking;
using PCAnalyzer.Boost;
using PCAnalyzer.Health;
using PCAnalyzer.Models;
using PCAnalyzer.Optimization;
using PCAnalyzer.Optimization.Tweaks;
using PCAnalyzer.Services;

namespace PCAnalyzer.ViewModels;

public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly ISettingsService _settingsService;
    private readonly IScanService _scanService;
    private readonly IApplicationLogger _logger;
    private readonly IGameDetectionService _gameDetectionService;
    private readonly PerformanceProfileProvider _profileProvider;
    private readonly OptimizationEngine _optimizationEngine;
    private readonly OptimizationActionLibrary _actionLibrary;
    private readonly IDialogService _dialogs = new MessageBoxDialogService();
    private readonly AsyncCommand _undoAllTweaksCommand;
    private readonly GameBoostService _boostService = new(new WindowsBoostSystem());
    private readonly AsyncCommand _startBoostCommand;
    private readonly AsyncCommand _endBoostCommand;
    private readonly AsyncCommand _boostBenchmarkCommand;
    private readonly UpdateService _updateService = new();
    private readonly AsyncCommand _checkUpdatesCommand;
    private readonly AsyncCommand _installUpdateCommand;
    private AvailableUpdate? _availableUpdate;
    private string _updateStatus = string.Empty;
    private bool _isUpdating;
    private readonly UserSettings _settings;
    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _captureProgressTimer;
    private readonly DispatcherTimer _liveTelemetryTimer;
    private readonly SemaphoreSlim _liveTransitionGate = new(1, 1);
    private readonly LiveFpsMonitorService _liveFpsMonitor = new();
    private readonly GpuMemoryProbe _gpuMemoryProbe = new();
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly object _scanSync = new();
    private readonly AsyncCommand _refreshCommand;
    private readonly AsyncCommand _applyCommand;
    private readonly AsyncCommand _restoreCommand;
    private readonly AsyncCommand _captureBeforeCommand;
    private readonly AsyncCommand _captureAfterCommand;
    private readonly PresentMonCaptureService _captureService = new(new PresentMonCsvReader());
    private readonly BenchmarkHistoryService _benchmarkHistory = new();
    private readonly PresentMonCsvReader _csvReader = new();
    private readonly Dictionary<string, FrameMetrics> _reanalyzedMetrics = new(StringComparer.OrdinalIgnoreCase);
    private readonly SystemHealthService _healthService = new();
    private readonly AsyncCommand _refreshHealthCommand;

    private CancellationTokenSource? _scanCancellation;
    private Task _scanQueue = Task.CompletedTask;
    private long _latestScanRequest;
    private PerformanceMode _selectedPerformanceMode;
    private PerformanceMode _appliedPerformanceMode;
    private SystemSnapshot _systemSnapshot = SystemSnapshot.Empty;
    private IReadOnlyList<ProcessInfo> _allProcesses = [];
    private IReadOnlyList<ProcessInfo> _topCpuProcesses = [];
    private IReadOnlyList<ProcessInfo> _topMemoryProcesses = [];
    private IReadOnlyList<OptimizationActionResult> _optimizationResults = [];
    private IReadOnlyList<HealthCheckItem> _healthChecks = [];
    private string _healthStatus = "Checking your PC…";
    private string _tweakStatus = "Each tweak saves the exact previous value, so Undo puts it back.";
    private bool _isTweaking;
    private IReadOnlyList<BoostCandidateViewModel> _boostCandidates = [];
    private IReadOnlyList<string> _boostLog = [];
    private string _boostStatus = "Pick your game, tick what may be paused, then start the boost.";
    private string _boostBenchmarkSummary = string.Empty;
    private bool _isBoostBusy;
    private int? _autoBoostSuppressedProcessId;
    private IReadOnlyList<ProcessInfo> _captureTargets = [];
    private IReadOnlyList<ProcessInfo> _eligibleCaptureTargets = [];
    private ProcessInfo? _selectedCaptureTarget;
    private string _gameSearchText = string.Empty;
    private DateTimeOffset _captureStartedAt;
    private int _captureSecondsRemaining;
    private IReadOnlyList<BenchmarkRun> _benchmarkRuns = [];
    private BenchmarkRunSet? _beforeRuns;
    private BenchmarkRunSet? _afterRuns;
    private BenchmarkComparison? _benchmarkComparison;
    private BottleneckAnalysis? _bottleneck;
    private string _bottleneckSource = "Capture a run to see whether the CPU or the GPU limits your frame rate.";
    private CancellationTokenSource? _captureCancellation;
    private CancellationTokenSource? _liveCancellation;
    private Task? _liveMonitorTask;
    private int _liveRevision;
    private bool _liveTelemetryBusy;
    private DateTimeOffset _lastLiveFrameAt;
    private bool _liveMetricsEnabled;
    private bool _inGameOverlayEnabled;
    private string _liveFpsDisplay = "—";
    private double? _liveFps;
    private string _liveFpsBasisDisplay = "Waiting for frames";
    private string _liveGameRamDisplay = "—";
    private string _liveGameVramDisplay = "—";
    private string _liveStatus = "Off. Enable live counters after selecting a running game.";
    private string _presentMonExecutablePath = PresentMonCaptureService.FindInstalledExecutable() ?? string.Empty;
    private string _captureStatus = "Select a running game to record a 30-second baseline.";
    private string _comparisonStatus = "Capture a before run, then an after run of the same game and scene.";
    private int _potentialGamingImpactCount;
    private string _lastUpdated = "Waiting for first sample";
    private string _statusMessage = "Monitoring is read-only. Apply is required for approved system changes.";
    private string _operationStatus = "No optimization has been run in this session.";
    private bool _isStarted;
    private bool _isScanning;
    private bool _isApplying;
    private bool _isRestoring;
    private bool _isCapturing;

    public MainViewModel()
    {
        var classificationService = new ProcessClassificationService();
        var processMonitorService = new ProcessMonitorService(classificationService);
        var systemMonitorService = new SystemMonitorService();
        _settingsService = new SettingsService();
        _logger = new FileApplicationLogger();
        _scanService = new ScanService(processMonitorService, systemMonitorService);
        _gameDetectionService = new GameDetectionService();

        _actionLibrary = new OptimizationActionLibrary();
        _profileProvider = new PerformanceProfileProvider(_actionLibrary);
        _optimizationEngine = new OptimizationEngine(_settingsService, _logger, _actionLibrary);
        TweakCards = _actionLibrary.Tweaks
            .Select(tweak => new TweakCardViewModel(tweak, ApplyTweakAsync, UndoTweakAsync, () => IsBusy))
            .ToArray();

        _settings = _settingsService.Load();
        _selectedPerformanceMode = _settings.SelectedPerformanceMode;
        _appliedPerformanceMode = _settings.AppliedPerformanceMode;
        _liveMetricsEnabled = _settings.LiveMetricsEnabled;
        _inGameOverlayEnabled = _settings.InGameOverlayEnabled;
        if (_settings.ComparisonStartedAt is null)
        {
            // Runs from before multi-run comparisons existed were captured without
            // GPU tracking, so the first comparison starts clean.
            _settings.ComparisonStartedAt = DateTimeOffset.Now;
            TrySaveSettings();
        }
        if (_liveMetricsEnabled)
        {
            _liveStatus = "On. Select a running game to start live counters.";
        }
        _benchmarkRuns = _benchmarkHistory.Load();
        if (string.IsNullOrEmpty(_presentMonExecutablePath))
        {
            _captureStatus = "PresentMon was not detected. Browse to its console executable, then select a running game.";
        }

        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(3)
        };
        _refreshTimer.Tick += RefreshTimer_Tick;
        _captureProgressTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _captureProgressTimer.Tick += CaptureProgressTimer_Tick;
        _liveTelemetryTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _liveTelemetryTimer.Tick += LiveTelemetryTimer_Tick;

        _refreshCommand = new AsyncCommand(
            RequestScanAsync,
            () => !IsApplying && !IsRestoring && !IsCapturing,
            allowConcurrentExecutions: true);
        _applyCommand = new AsyncCommand(
            ApplySelectedModeAsync,
            () => !IsScanning && !IsApplying && !IsRestoring && !IsCapturing);
        _restoreCommand = new AsyncCommand(
            RestorePreviousSettingsAsync,
            () => !IsScanning
                && !IsApplying
                && !IsRestoring
                && !IsCapturing
                && _settings.AppliedOptimizationStates.Count > 0);
        _captureBeforeCommand = new AsyncCommand(
            () => CaptureAsync(BenchmarkStage.Before), CanCapture);
        _captureAfterCommand = new AsyncCommand(
            () => CaptureAsync(BenchmarkStage.After), () => CanCapture() && BeforeRuns is not null);
        CancelCaptureCommand = new DelegateCommand(
            () => _captureCancellation?.Cancel(), () => IsCapturing);
        NewComparisonCommand = new DelegateCommand(StartNewComparison, () => !IsCapturing);
        _refreshHealthCommand = new AsyncCommand(RefreshHealthAsync);
        _undoAllTweaksCommand = new AsyncCommand(UndoAllTweaksAsync, () => !IsBusy && HasSavedTweaks);
        RestartAsAdministratorCommand = new DelegateCommand(RestartAsAdministrator);
        _startBoostCommand = new AsyncCommand(StartBoostAsync, CanStartBoost);
        _endBoostCommand = new AsyncCommand(() => EndBoostAsync("Boost ended."), () => IsBoostActive && !_isBoostBusy);
        _boostBenchmarkCommand = new AsyncCommand(BoostBenchmarkAsync, () => CanStartBoost() && CanCapture());
        _checkUpdatesCommand = new AsyncCommand(() => CheckForUpdatesAsync(userRequested: true), () => !_isUpdating);
        _installUpdateCommand = new AsyncCommand(InstallUpdateAsync, () => _availableUpdate is not null && !_isUpdating && !IsCapturing);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<PerformanceModeOption> PerformanceModes => PerformanceModeCatalog.All;

    public ICommand RefreshCommand => _refreshCommand;

    public ICommand ApplyCommand => _applyCommand;

    public ICommand RestoreCommand => _restoreCommand;

    public ICommand CaptureBeforeCommand => _captureBeforeCommand;

    public ICommand CaptureAfterCommand => _captureAfterCommand;

    public ICommand CancelCaptureCommand { get; }

    public ICommand NewComparisonCommand { get; }

    public ICommand RefreshHealthCommand => _refreshHealthCommand;

    public ICommand UndoAllTweaksCommand => _undoAllTweaksCommand;

    public ICommand CheckUpdatesCommand => _checkUpdatesCommand;

    public ICommand InstallUpdateCommand => _installUpdateCommand;

    public string VersionDisplay => $"Version {UpdateService.CurrentVersion}";

    public bool IsUpdateAvailable => _availableUpdate is not null;

    public string UpdateStatus
    {
        get => _updateStatus;
        private set => SetField(ref _updateStatus, value);
    }

    public ICommand StartBoostCommand => _startBoostCommand;

    public ICommand EndBoostCommand => _endBoostCommand;

    public ICommand BoostBenchmarkCommand => _boostBenchmarkCommand;

    public IReadOnlyList<BoostCandidateViewModel> BoostCandidates
    {
        get => _boostCandidates;
        private set => SetField(ref _boostCandidates, value);
    }

    public IReadOnlyList<string> BoostLog
    {
        get => _boostLog;
        private set => SetField(ref _boostLog, value);
    }

    public string BoostStatus
    {
        get => _boostStatus;
        private set => SetField(ref _boostStatus, value);
    }

    public string BoostBenchmarkSummary
    {
        get => _boostBenchmarkSummary;
        private set => SetField(ref _boostBenchmarkSummary, value);
    }

    public bool IsBoostActive => _settings.ActiveBoostSession is not null;

    public bool CanEditBoostChecklist => !IsBoostActive && !_isBoostBusy;

    public string BoostTargetDisplay => IsBoostActive
        ? $"Boosting {_settings.ActiveBoostSession!.GameName} (PID {_settings.ActiveBoostSession.GameProcessId})"
        : SelectedCaptureTarget is { } game
            ? $"Game: {game.Name} (PID {game.Id})"
            : "No game selected. Pick it in Live Monitor or Game Benchmark.";

    /// <summary>Starts a boost automatically whenever the selected game is found running.</summary>
    public bool AutoBoostEnabled
    {
        get => _settings.AutoBoostGame is not null;
        set
        {
            string? game = value ? SelectedCaptureTarget?.Name ?? _settings.AutoBoostGame : null;
            if (value && game is null)
            {
                BoostStatus = "Select the game first, then turn on automatic boost.";
                OnPropertyChanged();
                return;
            }

            _settings.AutoBoostGame = game;
            SaveBoostSelections();
            OnPropertyChanged();
            OnPropertyChanged(nameof(AutoBoostDisplay));
        }
    }

    public string AutoBoostDisplay => _settings.AutoBoostGame is { } game
        ? $"Boost automatically whenever {game} starts"
        : "Boost automatically whenever the selected game starts";

    public ICommand RestartAsAdministratorCommand { get; }

    public IReadOnlyList<TweakCardViewModel> TweakCards { get; }

    public IReadOnlyList<TweakCardViewModel> SafeTweakCards => TweakCards.Where(card => !card.IsAdvanced).ToArray();

    public IReadOnlyList<TweakCardViewModel> AdvancedTweakCards => TweakCards.Where(card => card.IsAdvanced).ToArray();

    public bool IsElevated { get; } = Elevation.IsElevated;

    public bool ShowElevationBanner => !IsElevated;

    public string TweakStatus
    {
        get => _tweakStatus;
        private set => SetField(ref _tweakStatus, value);
    }

    private bool HasSavedTweaks => _settings.AppliedOptimizationStates.Any(IsTweakState);

    private bool IsBusy => IsScanning || IsApplying || IsRestoring || IsCapturing || _isTweaking || _isBoostBusy;

    public IReadOnlyList<HealthCheckItem> HealthChecks
    {
        get => _healthChecks;
        private set => SetField(ref _healthChecks, value);
    }

    public string HealthStatus
    {
        get => _healthStatus;
        private set => SetField(ref _healthStatus, value);
    }

    public IReadOnlyList<ProcessInfo> CaptureTargets
    {
        get => _captureTargets;
        private set
        {
            if (SetField(ref _captureTargets, value))
            {
                OnPropertyChanged(nameof(CaptureTargetCountDisplay));
            }
        }
    }

    public string CaptureTargetCountDisplay => $"{CaptureTargets.Count} matching processes";

    public bool LiveMetricsEnabled
    {
        get => _liveMetricsEnabled;
        set
        {
            if (_liveMetricsEnabled == value)
            {
                return;
            }

            _settings.LiveMetricsEnabled = value;
            try
            {
                _settingsService.Save(_settings);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _settings.LiveMetricsEnabled = _liveMetricsEnabled;
                LiveStatus = "The live counter preference could not be saved. Check application-data access.";
                return;
            }

            SetField(ref _liveMetricsEnabled, value);
            OnPropertyChanged(nameof(OverlayTargetProcessId));
            if (!value && InGameOverlayEnabled)
            {
                InGameOverlayEnabled = false;
            }

            RefreshLiveMonitoring();
        }
    }

    /// <summary>
    /// Shows live FPS in a click-through window above the game. It needs live counters,
    /// so turning it on also turns those on.
    /// </summary>
    public bool InGameOverlayEnabled
    {
        get => _inGameOverlayEnabled;
        set
        {
            if (_inGameOverlayEnabled == value)
            {
                return;
            }

            _settings.InGameOverlayEnabled = value;
            if (!TrySaveSettings())
            {
                _settings.InGameOverlayEnabled = _inGameOverlayEnabled;
                LiveStatus = "The overlay preference could not be saved. Check application-data access.";
                return;
            }

            SetField(ref _inGameOverlayEnabled, value);
            OnPropertyChanged(nameof(OverlayTargetProcessId));
            if (value && !LiveMetricsEnabled)
            {
                LiveMetricsEnabled = true;
            }
        }
    }

    /// <summary>The game the overlay should follow, or null while it should be hidden.</summary>
    public int? OverlayTargetProcessId =>
        InGameOverlayEnabled && LiveMetricsEnabled && !IsCapturing ? SelectedCaptureTarget?.Id : null;

    public string LiveFpsDisplay
    {
        get => _liveFpsDisplay;
        private set => SetField(ref _liveFpsDisplay, value);
    }

    /// <summary>Latest rolling FPS, or null while no frames are arriving.</summary>
    public double? LiveFps
    {
        get => _liveFps;
        private set => SetField(ref _liveFps, value);
    }

    public string LiveFpsBasisDisplay
    {
        get => _liveFpsBasisDisplay;
        private set => SetField(ref _liveFpsBasisDisplay, value);
    }

    public string LiveGameRamDisplay
    {
        get => _liveGameRamDisplay;
        private set => SetField(ref _liveGameRamDisplay, value);
    }

    public string LiveGameVramDisplay
    {
        get => _liveGameVramDisplay;
        private set => SetField(ref _liveGameVramDisplay, value);
    }

    public string LiveStatus
    {
        get => _liveStatus;
        private set => SetField(ref _liveStatus, value);
    }

    public string GameSearchText
    {
        get => _gameSearchText;
        set
        {
            if (SetField(ref _gameSearchText, value ?? string.Empty))
            {
                FilterCaptureTargets();
            }
        }
    }

    public ProcessInfo? SelectedCaptureTarget
    {
        get => _selectedCaptureTarget;
        set
        {
            if (value is not null
                && _selectedCaptureTarget is not null
                && value.Id == _selectedCaptureTarget.Id
                && string.Equals(value.Name, _selectedCaptureTarget.Name, StringComparison.OrdinalIgnoreCase))
            {
                // Same running game with refreshed counters. Restarting the live PresentMon
                // helper here dropped live FPS whenever any other process started or exited.
                SetField(ref _selectedCaptureTarget, value);
                return;
            }

            if (SetField(ref _selectedCaptureTarget, value))
            {
                OnPropertyChanged(nameof(OverlayTargetProcessId));
                LoadSelectedComparison();
                UpdateCommandStates();
                RefreshLiveMonitoring();
            }
        }
    }

    public string PresentMonExecutablePath
    {
        get => _presentMonExecutablePath;
        set
        {
            if (SetField(ref _presentMonExecutablePath, value))
            {
                UpdateCommandStates();
                RefreshLiveMonitoring();
            }
        }
    }

    public string CaptureStatus
    {
        get => _captureStatus;
        private set => SetField(ref _captureStatus, value);
    }

    public string ComparisonStatus
    {
        get => _comparisonStatus;
        private set => SetField(ref _comparisonStatus, value);
    }

    public BenchmarkRunSet? BeforeRuns
    {
        get => _beforeRuns;
        private set => SetField(ref _beforeRuns, value);
    }

    public BenchmarkRunSet? AfterRuns
    {
        get => _afterRuns;
        private set => SetField(ref _afterRuns, value);
    }

    public BenchmarkComparison? BenchmarkComparison
    {
        get => _benchmarkComparison;
        private set => SetField(ref _benchmarkComparison, value);
    }

    public BottleneckAnalysis? Bottleneck
    {
        get => _bottleneck;
        private set => SetField(ref _bottleneck, value);
    }

    public string BottleneckSource
    {
        get => _bottleneckSource;
        private set => SetField(ref _bottleneckSource, value);
    }

    public bool IsCapturing
    {
        get => _isCapturing;
        private set
        {
            if (SetField(ref _isCapturing, value))
            {
                OnPropertyChanged(nameof(IsModeSelectionEnabled));
                OnPropertyChanged(nameof(CanEditCaptureSelection));
                OnPropertyChanged(nameof(OverlayTargetProcessId));
                OnPropertyChanged(nameof(ActivityDisplay));
                OnPropertyChanged(nameof(CaptureCountdownDisplay));
                UpdateCommandStates();
            }
        }
    }

    public bool CanEditCaptureSelection => !IsCapturing;

    public string ActivityDisplay => IsCapturing ? "CAPTURING"
        : _isTweaking ? "TWEAKING"
        : IsApplying ? "APPLYING"
        : IsRestoring ? "RESTORING"
        : IsScanning ? "SCANNING"
        : "READY";

    public int CaptureProgressPercent => IsCapturing
        ? (int)Math.Clamp(
            (PresentMonCaptureService.CaptureSeconds - _captureSecondsRemaining) * 100d
                / PresentMonCaptureService.CaptureSeconds,
            0,
            100)
        : 0;

    public string CaptureCountdownDisplay => IsCapturing
        ? _captureSecondsRemaining > 0
            ? $"{_captureSecondsRemaining}s remaining"
            : "Processing frames…"
        : string.Empty;

    public PerformanceMode SelectedPerformanceMode
    {
        get => _selectedPerformanceMode;
        set
        {
            if (!SetField(ref _selectedPerformanceMode, value))
            {
                return;
            }

            _settings.SelectedPerformanceMode = value;
            OnPropertyChanged(nameof(SelectedModeDescription));
            OnPropertyChanged(nameof(ModeSelectionStatus));
            OnPropertyChanged(nameof(IsSelectedModeApplied));
            SaveSelectedMode();
        }
    }

    public PerformanceMode AppliedPerformanceMode
    {
        get => _appliedPerformanceMode;
        private set
        {
            if (!SetField(ref _appliedPerformanceMode, value))
            {
                return;
            }

            OnPropertyChanged(nameof(AppliedModeDisplay));
            OnPropertyChanged(nameof(ModeSelectionStatus));
            OnPropertyChanged(nameof(IsSelectedModeApplied));
        }
    }

    public string SelectedModeDescription =>
        PerformanceModeCatalog.Get(SelectedPerformanceMode).Description;

    public string AppliedModeDisplay =>
        PerformanceModeCatalog.Get(AppliedPerformanceMode).DisplayName;

    public string ModeSelectionStatus => SelectedPerformanceMode == AppliedPerformanceMode
        ? "Selected mode is currently active."
        : "Changes have not been applied.";

    public bool IsSelectedModeApplied => SelectedPerformanceMode == AppliedPerformanceMode;

    public SystemSnapshot SystemSnapshot
    {
        get => _systemSnapshot;
        private set => SetField(ref _systemSnapshot, value);
    }

    public IReadOnlyList<ProcessInfo> TopCpuProcesses
    {
        get => _topCpuProcesses;
        private set => SetField(ref _topCpuProcesses, value);
    }

    public IReadOnlyList<ProcessInfo> TopMemoryProcesses
    {
        get => _topMemoryProcesses;
        private set => SetField(ref _topMemoryProcesses, value);
    }

    public IReadOnlyList<OptimizationActionResult> OptimizationResults
    {
        get => _optimizationResults;
        private set => SetField(ref _optimizationResults, value);
    }

    public int PotentialGamingImpactCount
    {
        get => _potentialGamingImpactCount;
        private set => SetField(ref _potentialGamingImpactCount, value);
    }

    public string LastUpdated
    {
        get => _lastUpdated;
        private set => SetField(ref _lastUpdated, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetField(ref _statusMessage, value);
    }

    public string OperationStatus
    {
        get => _operationStatus;
        private set => SetField(ref _operationStatus, value);
    }

    public bool IsScanning
    {
        get => _isScanning;
        private set
        {
            if (SetField(ref _isScanning, value))
            {
                OnPropertyChanged(nameof(RefreshButtonText));
                OnPropertyChanged(nameof(ActivityDisplay));
                UpdateCommandStates();
            }
        }
    }

    public bool IsApplying
    {
        get => _isApplying;
        private set
        {
            if (SetField(ref _isApplying, value))
            {
                OnPropertyChanged(nameof(IsModeSelectionEnabled));
                OnPropertyChanged(nameof(ActivityDisplay));
                UpdateCommandStates();
            }
        }
    }

    public bool IsRestoring
    {
        get => _isRestoring;
        private set
        {
            if (SetField(ref _isRestoring, value))
            {
                OnPropertyChanged(nameof(IsModeSelectionEnabled));
                OnPropertyChanged(nameof(ActivityDisplay));
                UpdateCommandStates();
            }
        }
    }

    public bool IsModeSelectionEnabled => !IsApplying && !IsRestoring && !IsCapturing && !_isTweaking;

    public string RefreshButtonText => IsScanning ? "Restart scan" : "Refresh scan";

    public async Task StartAsync()
    {
        if (_isStarted)
        {
            return;
        }

        _isStarted = true;
        _ = RefreshHealthAsync();
        _ = RefreshTweakStatesAsync();
        UpdateService.CleanUpPreviousVersion();
        _ = CheckForUpdatesAsync(userRequested: false);
        await RequestScanAsync();
        await RecoverBoostSessionAsync();
        _refreshTimer.Start();
        RefreshLiveMonitoring();
    }

    public void Dispose()
    {
        _refreshTimer.Stop();
        _captureProgressTimer.Stop();
        _liveTelemetryTimer.Stop();
        _lifetimeCancellation.Cancel();
        _captureCancellation?.Cancel();
        _liveCancellation?.Cancel();
        lock (_scanSync)
        {
            _scanCancellation?.Cancel();
        }
    }

    private async void RefreshTimer_Tick(object? sender, EventArgs e)
    {
        if (!IsScanning && !IsApplying && !IsRestoring && !IsCapturing)
        {
            await RequestScanAsync();
        }
    }

    private void CaptureProgressTimer_Tick(object? sender, EventArgs e)
    {
        _captureSecondsRemaining = Math.Max(
            0,
            PresentMonCaptureService.CaptureSeconds
                - (int)(DateTimeOffset.UtcNow - _captureStartedAt).TotalSeconds);
        OnPropertyChanged(nameof(CaptureProgressPercent));
        OnPropertyChanged(nameof(CaptureCountdownDisplay));
    }

    private async void LiveTelemetryTimer_Tick(object? sender, EventArgs e) =>
        await SampleLiveTelemetryAsync();

    private async Task RequestScanAsync()
    {
        CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            _lifetimeCancellation.Token);
        Task previousScan;
        Task queuedScan;
        long requestId;

        lock (_scanSync)
        {
            _scanCancellation?.Cancel();
            previousScan = _scanQueue;
            _scanCancellation = cancellation;
            requestId = ++_latestScanRequest;
            queuedScan = RunQueuedScanAsync(
                previousScan,
                requestId,
                cancellation.Token);
            _scanQueue = queuedScan;
        }

        await queuedScan;
    }

    private async Task RunQueuedScanAsync(
        Task previousScan,
        long requestId,
        CancellationToken cancellationToken)
    {
        try
        {
            try
            {
                await previousScan;
            }
            catch (OperationCanceledException)
            {
                // A replacement scan waits until the canceled scan has unwound.
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (requestId == _latestScanRequest)
            {
                IsScanning = true;
                StatusMessage = "Scanning system state…";
            }

            await _logger.LogAsync("INFO", "scan_started", string.Empty, cancellationToken);
            ScanResult result = await _scanService.ScanAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            if (requestId != _latestScanRequest)
            {
                return;
            }

            SystemSnapshot = result.SystemSnapshot;
            _allProcesses = result.AllProcesses;
            UpdateCaptureTargets();
            UpdateBoostAfterScan();
            TopCpuProcesses = result.TopCpuProcesses;
            TopMemoryProcesses = result.TopMemoryProcesses;
            PotentialGamingImpactCount = result.PotentialGamingImpactCount;
            LastUpdated = $"Updated {DateTime.Now:t}";
            StatusMessage = $"Scan complete · {AppliedModeDisplay} profile active.";
            await _logger.LogAsync(
                "INFO",
                "scan_completed",
                $"Processes={result.SystemSnapshot.ProcessCount};PotentialImpact={result.PotentialGamingImpactCount}");
        }
        catch (OperationCanceledException)
        {
            await _logger.LogAsync("INFO", "scan_cancelled", "A newer scan or operation replaced this scan.");
            if (requestId == _latestScanRequest && !_lifetimeCancellation.IsCancellationRequested)
            {
                StatusMessage = "Scan canceled.";
            }
        }
        catch (Exception exception)
        {
            await _logger.LogAsync("ERROR", "scan_failed", exception.GetType().Name);
            if (requestId == _latestScanRequest)
            {
                StatusMessage = "The scan could not complete. Existing results were kept.";
            }
        }
        finally
        {
            if (requestId == _latestScanRequest)
            {
                IsScanning = false;
            }
        }
    }

    private async Task ApplySelectedModeAsync()
    {
        IsApplying = true;
        OptimizationResults = [];
        PerformanceMode targetMode = SelectedPerformanceMode;
        OperationStatus = $"Applying {PerformanceModeCatalog.Get(targetMode).DisplayName}…";
        StatusMessage = "Evaluating approved optimization actions…";

        try
        {
            OptimizationPlan plan = _profileProvider.CreatePlan(targetMode);
            GameProcessInfo? activeGame = SelectedGame() ?? _gameDetectionService.DetectActiveGame(_allProcesses);
            var context = new OptimizationContext(
                targetMode,
                SystemSnapshot,
                _allProcesses,
                activeGame,
                _settings);
            var displayedResults = new List<OptimizationActionResult>();
            var progress = new Progress<OptimizationActionResult>(result =>
            {
                displayedResults.Add(result);
                OptimizationResults = displayedResults.ToArray();
                OperationStatus = $"{result.ActionName}: {result.StatusDisplay}";
            });

            OptimizationExecutionResult execution = await _optimizationEngine.ApplyAsync(
                plan,
                context,
                progress,
                _lifetimeCancellation.Token);
            OptimizationResults = execution.ActionResults;

            if (execution.Succeeded)
            {
                AppliedPerformanceMode = _settings.AppliedPerformanceMode;
                int appliedCount = execution.ActionResults.Count(result =>
                    result.Status is OptimizationResultStatus.Applied or OptimizationResultStatus.Restored);
                int alreadyCount = execution.ActionResults.Count(result =>
                    result.Status == OptimizationResultStatus.AlreadyOptimized);
                OperationStatus = $"{plan.Name} is active — {execution.ActionResults.Count} actions evaluated, {appliedCount} changed, {alreadyCount} already optimized.";
                StatusMessage = $"{plan.Name} was applied successfully.";
            }
            else
            {
                OperationStatus = $"{plan.Name} was not marked active because at least one action failed.";
                StatusMessage = "Apply did not complete successfully. Review the optimization results.";
            }
        }
        catch (OperationCanceledException)
        {
            OperationStatus = "Apply canceled. Completed persistent actions remain available to Restore.";
            StatusMessage = "Apply canceled.";
        }
        catch (Exception exception)
        {
            await _logger.LogAsync("ERROR", "optimization_ui_failed", exception.GetType().Name);
            OperationStatus = "Apply failed safely. The selected mode was not marked active.";
            StatusMessage = "Apply failed. Review the local application log for technical details.";
        }
        finally
        {
            IsApplying = false;
            OnPropertyChanged(nameof(ModeSelectionStatus));
            UpdateCommandStates();
            _ = RefreshTweakStatesAsync();
        }
    }

    private async Task RestorePreviousSettingsAsync()
    {
        IsRestoring = true;
        OptimizationResults = [];
        OperationStatus = "Restoring settings changed by PCAnalyzer…";
        StatusMessage = "Restoring captured previous values…";

        try
        {
            var context = new OptimizationContext(
                AppliedPerformanceMode,
                SystemSnapshot,
                _allProcesses,
                SelectedGame() ?? _gameDetectionService.DetectActiveGame(_allProcesses),
                _settings);
            var displayedResults = new List<OptimizationActionResult>();
            var progress = new Progress<OptimizationActionResult>(result =>
            {
                displayedResults.Add(result);
                OptimizationResults = displayedResults.ToArray();
                OperationStatus = $"{result.ActionName}: {result.StatusDisplay}";
            });

            IReadOnlyList<OptimizationActionResult> results = await _optimizationEngine.RestoreAllAsync(
                context,
                progress,
                _lifetimeCancellation.Token);
            OptimizationResults = results;

            if (results.All(result => !result.IsFailure))
            {
                AppliedPerformanceMode = _settings.AppliedPerformanceMode;
                OperationStatus = "All settings changed by PCAnalyzer were restored.";
                StatusMessage = "Restore completed successfully.";
            }
            else
            {
                OperationStatus = "Some settings could not be restored. Failed rollback records were retained.";
                StatusMessage = "Restore needs review.";
            }
        }
        catch (OperationCanceledException)
        {
            OperationStatus = "Restore canceled. Unrestored state was retained.";
            StatusMessage = "Restore canceled.";
        }
        catch (Exception exception)
        {
            await _logger.LogAsync("ERROR", "restore_ui_failed", exception.GetType().Name);
            OperationStatus = "Restore failed safely. Saved rollback state was retained where possible.";
            StatusMessage = "Restore failed. Review the local application log.";
        }
        finally
        {
            IsRestoring = false;
            UpdateCommandStates();
            _ = RefreshTweakStatesAsync();
        }
    }

    private async Task RefreshHealthAsync()
    {
        HealthStatus = "Checking your PC…";
        try
        {
            HealthChecks = await _healthService.RunAsync(_lifetimeCancellation.Token);
            int problems = HealthChecks.Count(item => item.Status == Health.HealthStatus.Problem);
            int warnings = HealthChecks.Count(item => item.Status == Health.HealthStatus.Warning);
            HealthStatus = problems + warnings == 0
                ? $"All {HealthChecks.Count} checks look good · {DateTime.Now:t}"
                : $"{problems} to fix, {warnings} to check · {DateTime.Now:t}";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            HealthStatus = "The health check could not complete.";
            await _logger.LogAsync("ERROR", "health_check_failed", exception.GetType().Name);
        }
    }

    private bool IsTweakState(AppliedOptimizationState state) =>
        TweakCards.Any(card => string.Equals(card.Tweak.Id, state.ActionId, StringComparison.Ordinal));

    private async Task RefreshTweakStatesAsync()
    {
        foreach (TweakCardViewModel card in TweakCards)
        {
            try
            {
                card.State = await card.Tweak.DetectAsync(_lifetimeCancellation.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception)
            {
                card.State = TweakState.Unsupported("Unsupported: the current state could not be read.");
                await _logger.LogAsync("ERROR", "tweak_detect_failed", $"Tweak={card.Tweak.Id};{exception.GetType().Name}");
            }

            card.HasSavedState = _settings.AppliedOptimizationStates.Any(state =>
                string.Equals(state.ActionId, card.Tweak.Id, StringComparison.Ordinal));
        }

        _undoAllTweaksCommand.NotifyCanExecuteChanged();
    }

    private OptimizationContext CreateTweakContext() =>
        new(
            // The power-plan tweak reuses the profile action, which switches plans for performance profiles.
            PerformanceMode.MaximumFps,
            SystemSnapshot,
            _allProcesses,
            SelectedGame(),
            _settings);

    private async Task ApplyTweakAsync(TweakCardViewModel card)
    {
        ITweak tweak = card.Tweak;
        if (tweak.RequiresAdministrator && !IsElevated)
        {
            card.LastResult = "Needs administrator rights. Use Restart as administrator above, then apply again.";
            TweakStatus = $"{tweak.Name} needs administrator rights.";
            return;
        }

        if (card.IsAdvanced)
        {
            string confirmation =
                $"{tweak.Description}\n\nWhat you may gain: {tweak.ExpectedBenefit}\n\nTrade-off: {tweak.TradeOff}\n\n" +
                "PC Analyzer will first create a Windows restore point, and Undo puts back the exact previous values.\n\nApply this Advanced tweak?";
            if (!_dialogs.Confirm($"Advanced tweak: {tweak.Name}", confirmation))
            {
                card.LastResult = "Not applied.";
                return;
            }
        }

        SetTweaking(true);
        try
        {
            if (card.IsAdvanced)
            {
                TweakStatus = "Creating a Windows restore point…";
                RestorePointResult restorePoint = await RestorePointService.CreateAsync($"PC Analyzer: before {tweak.Name}");
                await _logger.LogAsync(restorePoint.Created ? "INFO" : "ERROR", "restore_point", restorePoint.Message);
                if (!restorePoint.Created
                    && !_dialogs.Confirm(
                        "Restore point not created",
                        $"{restorePoint.Message}\n\nUndo in PC Analyzer still restores the exact previous values. Apply {tweak.Name} anyway?"))
                {
                    card.LastResult = "Not applied: no restore point.";
                    TweakStatus = restorePoint.Message;
                    return;
                }
            }

            TweakStatus = $"Applying {tweak.Name}…";
            await _logger.LogAsync("INFO", "tweak_apply", $"Tweak={tweak.Id}");
            OptimizationActionResult result = await _optimizationEngine.ApplyActionAsync(
                tweak, CreateTweakContext(), _lifetimeCancellation.Token);
            card.LastResult = result.Message;
            TweakStatus = $"{tweak.Name}: {result.StatusDisplay}";
            await _logger.LogAsync(result.IsFailure ? "ERROR" : "INFO", "tweak_apply_result", $"Tweak={tweak.Id};Status={result.Status}");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            card.LastResult = $"Failed safely: {exception.Message}";
            await _logger.LogAsync("ERROR", "tweak_apply_failed", $"Tweak={tweak.Id};{exception.GetType().Name}");
        }
        finally
        {
            SetTweaking(false);
            await RefreshTweakStatesAsync();
        }
    }

    private Task UndoTweakAsync(TweakCardViewModel card) =>
        RestoreTweaksAsync(state => string.Equals(state.ActionId, card.Tweak.Id, StringComparison.Ordinal), card.Tweak.Name);

    private Task UndoAllTweaksAsync() => RestoreTweaksAsync(IsTweakState, "all tweaks");

    private async Task RestoreTweaksAsync(Func<AppliedOptimizationState, bool> include, string label)
    {
        SetTweaking(true);
        TweakStatus = $"Undoing {label}…";
        try
        {
            await _logger.LogAsync("INFO", "tweak_undo", $"Target={label}");
            IReadOnlyList<OptimizationActionResult> results = await _optimizationEngine.RestoreAsync(
                CreateTweakContext(), include, null, _lifetimeCancellation.Token);
            foreach (OptimizationActionResult result in results)
            {
                if (TweakCards.FirstOrDefault(card => card.Tweak.Id == result.ActionId) is { } card)
                {
                    card.LastResult = result.Message;
                }
            }

            int failed = results.Count(result => result.IsFailure);
            TweakStatus = failed == 0
                ? $"Undid {label}: {results.Count} change(s) restored."
                : $"{failed} change(s) could not be restored. Their saved values were kept so you can try again.";
            AppliedPerformanceMode = _settings.AppliedPerformanceMode;
            await _logger.LogAsync(failed == 0 ? "INFO" : "ERROR", "tweak_undo_result", $"Target={label};Failed={failed}");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            TweakStatus = $"Undo failed safely: {exception.Message}";
            await _logger.LogAsync("ERROR", "tweak_undo_failed", exception.GetType().Name);
        }
        finally
        {
            SetTweaking(false);
            await RefreshTweakStatesAsync();
        }
    }

    private void SetTweaking(bool value)
    {
        _isTweaking = value;
        OnPropertyChanged(nameof(ActivityDisplay));
        OnPropertyChanged(nameof(IsModeSelectionEnabled));
        UpdateCommandStates();
    }

    private void RestartAsAdministrator()
    {
        if (IsBusy || IsBoostActive)
        {
            TweakStatus = "End Game Boost and wait for the current operation to finish, then restart as administrator.";
            return;
        }

        if (AdministratorRestart.TryStartElevated())
        {
            System.Windows.Application.Current.Shutdown();
        }
        else
        {
            TweakStatus = "Administrator restart was canceled. Tweaks that need it stay unavailable.";
        }
    }

    private async Task CheckForUpdatesAsync(bool userRequested)
    {
        _isUpdating = true;
        UpdateCommandStates();
        if (userRequested)
        {
            UpdateStatus = "Checking for updates…";
        }

        try
        {
            _availableUpdate = await _updateService.CheckAsync(_lifetimeCancellation.Token);
            UpdateStatus = _availableUpdate is { } update
                ? $"Version {update.Version} is available."
                : userRequested ? "You have the latest version." : string.Empty;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is System.Net.Http.HttpRequestException or System.Text.Json.JsonException
            or KeyNotFoundException or InvalidOperationException)
        {
            if (userRequested)
            {
                UpdateStatus = "Could not reach the update server. Check your internet connection.";
            }

            await _logger.LogAsync("ERROR", "update_check_failed", exception.GetType().Name);
        }
        finally
        {
            _isUpdating = false;
            OnPropertyChanged(nameof(IsUpdateAvailable));
            UpdateCommandStates();
        }
    }

    private async Task InstallUpdateAsync()
    {
        if (_availableUpdate is not { } update)
        {
            return;
        }

        _isUpdating = true;
        UpdateCommandStates();
        try
        {
            // Nothing Game Boost paused may stay paused while the app restarts.
            await EndBoostForExitAsync();
            UpdateStatus = $"Downloading version {update.Version}…";
            var progress = new Progress<int>(percent => UpdateStatus = $"Downloading version {update.Version}… {percent}%");
            string path = await _updateService.InstallAsync(update, progress, _lifetimeCancellation.Token);
            await _logger.LogAsync("INFO", "update_installed", $"Version={update.Version}");
            UpdateService.StartNewVersion(path);
            System.Windows.Application.Current.Shutdown();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is System.Net.Http.HttpRequestException or IOException
            or UnauthorizedAccessException or InvalidDataException or InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            UpdateStatus = $"Update failed, your current version is unchanged: {exception.Message}";
            await _logger.LogAsync("ERROR", "update_failed", exception.GetType().Name);
        }
        finally
        {
            _isUpdating = false;
            UpdateCommandStates();
        }
    }

    private bool CanStartBoost() =>
        !IsBoostActive && !_isBoostBusy && SelectedCaptureTarget is not null
        && !IsScanning && !IsApplying && !IsRestoring && !IsCapturing && !_isTweaking;

    private void UpdateBoostAfterScan()
    {
        if (_settings.ActiveBoostSession is { } session)
        {
            bool gameRunning = _allProcesses.Any(process =>
                process.Id == session.GameProcessId
                && string.Equals(process.Name, session.GameName, StringComparison.OrdinalIgnoreCase));
            if (!gameRunning && !_isBoostBusy)
            {
                _ = EndBoostAsync($"{session.GameName} closed, so the boost ended automatically.");
            }

            return;
        }

        RefreshBoostCandidates();
        if (_settings.AutoBoostGame is { } autoGame && !_isBoostBusy && !IsCapturing)
        {
            ProcessInfo? game = _allProcesses
                .Where(process => string.Equals(process.Name, autoGame, StringComparison.OrdinalIgnoreCase)
                    && process.Id != _autoBoostSuppressedProcessId)
                .MaxBy(process => process.WorkingSetBytes);
            if (game is not null)
            {
                _autoBoostSuppressedProcessId = game.Id;
                _ = StartBoostAsync(game, automatic: true);
            }
        }
    }

    private void RefreshBoostCandidates()
    {
        string? gameName = SelectedCaptureTarget?.Name;
        bool elevated = IsElevated;
        IEnumerable<BoostCandidate> found = GameBoostPolicy
            .FindAppCandidates(_allProcesses.Select(process => (process.Id, process.Name)), gameName)
            .Concat(GameBoostPolicy.FindServiceCandidates(WindowsServiceControl.IsRunning));

        var existing = BoostCandidates.ToDictionary(item => item.Candidate.Key, StringComparer.OrdinalIgnoreCase);
        bool remembered = _settings.BoostSelections.Count > 0;
        var updated = new List<BoostCandidateViewModel>();
        foreach (BoostCandidate candidate in found)
        {
            if (existing.TryGetValue(candidate.Key, out BoostCandidateViewModel? item))
            {
                item.Update(candidate);
                updated.Add(item);
                continue;
            }

            bool selected = remembered
                ? _settings.BoostSelections.Contains(candidate.Key, StringComparer.OrdinalIgnoreCase)
                : candidate.SelectedByDefault;
            updated.Add(new BoostCandidateViewModel(candidate, selected, !candidate.RequiresAdministrator || elevated));
        }

        if (updated.Count != BoostCandidates.Count || updated.Where((item, index) => item != BoostCandidates[index]).Any())
        {
            BoostCandidates = updated;
        }

        OnPropertyChanged(nameof(BoostTargetDisplay));
    }

    private void SaveBoostSelections()
    {
        if (BoostCandidates.Count > 0)
        {
            _settings.BoostSelections = BoostCandidates.Where(item => item.IsSelected).Select(item => item.Candidate.Key).ToList();
        }

        TrySaveSettings();
    }

    private Task StartBoostAsync() =>
        SelectedCaptureTarget is { } game ? StartBoostAsync(game, automatic: false) : Task.CompletedTask;

    private async Task StartBoostAsync(ProcessInfo game, bool automatic)
    {
        if (IsBoostActive || _isBoostBusy)
        {
            return;
        }

        if (automatic)
        {
            // An automatic boost uses the remembered checklist, not whatever is ticked on screen.
            RefreshBoostCandidates();
        }

        BoostCandidate[] selected = BoostCandidates.Where(item => item.IsSelected).Select(item => item.Candidate).ToArray();
        SaveBoostSelections();
        SetBoostBusy(true);
        BoostStatus = $"Boosting {game.Name}…";
        try
        {
            await _logger.LogAsync("INFO", "boost_started", $"Game={game.Name};Items={selected.Length};Auto={automatic}");
            (BoostSession session, BoostOutcome outcome) = await _boostService.StartAsync(
                game.Id,
                game.Name,
                selected,
                PersistBoostSession,
                _lifetimeCancellation.Token);
            PersistBoostSession(session);
            BoostLog = outcome.Log;
            BoostStatus = outcome.Failures == 0
                ? $"Game Boost is on for {game.Name}. Everything is restored when the game closes or you end the boost."
                : $"Game Boost is on for {game.Name}, but {outcome.Failures} item(s) could not be changed (see below).";
            await _logger.LogAsync(outcome.Failures == 0 ? "INFO" : "ERROR", "boost_active",
                $"Paused={session.SuspendedProcesses.Count};Services={string.Join(',', session.StoppedServices)};Failures={outcome.Failures}");
        }
        catch (Exception exception)
        {
            BoostStatus = $"Game Boost could not start: {exception.Message}. Anything already paused is being restored.";
            await _logger.LogAsync("ERROR", "boost_start_failed", exception.GetType().Name);
            SetBoostBusy(false);
            await EndBoostAsync("Game Boost was rolled back after an error.");
            return;
        }
        finally
        {
            SetBoostBusy(false);
        }
    }

    private async Task EndBoostAsync(string reason)
    {
        if (_settings.ActiveBoostSession is not { } session || _isBoostBusy)
        {
            return;
        }

        SetBoostBusy(true);
        BoostStatus = "Restoring everything Game Boost changed…";
        try
        {
            BoostOutcome outcome = await _boostService.EndAsync(session);
            _autoBoostSuppressedProcessId = session.GameProcessId;
            PersistBoostSession(null);
            BoostLog = outcome.Log;
            BoostStatus = outcome.Failures == 0
                ? $"{reason} Everything was restored."
                : $"{reason} {outcome.Failures} item(s) could not be restored automatically (see below).";
            await _logger.LogAsync(outcome.Failures == 0 ? "INFO" : "ERROR", "boost_ended", $"Reason={reason};Failures={outcome.Failures}");
        }
        catch (Exception exception)
        {
            BoostStatus = $"Restoring failed: {exception.Message}. The session was kept; press End boost to try again.";
            await _logger.LogAsync("ERROR", "boost_end_failed", exception.GetType().Name);
        }
        finally
        {
            SetBoostBusy(false);
            RefreshBoostCandidates();
        }
    }

    /// <summary>Called when the window closes so a boost never outlives PC Analyzer.</summary>
    public Task EndBoostForExitAsync() =>
        IsBoostActive ? EndBoostAsync("PC Analyzer closed.") : Task.CompletedTask;

    private async Task RecoverBoostSessionAsync()
    {
        if (_settings.ActiveBoostSession is not { } session)
        {
            return;
        }

        bool gameRunning = _allProcesses.Any(process =>
            process.Id == session.GameProcessId
            && string.Equals(process.Name, session.GameName, StringComparison.OrdinalIgnoreCase));
        if (gameRunning)
        {
            BoostStatus = $"Game Boost from the last session is still active for {session.GameName}. It ends when the game closes.";
            OnBoostStateChanged();
            return;
        }

        await EndBoostAsync("A Game Boost from a previous session was still active.");
    }

    private void PersistBoostSession(BoostSession? session)
    {
        _settings.ActiveBoostSession = session;
        if (!TrySaveSettings())
        {
            BoostStatus = "Warning: the boost record could not be saved. Keep PC Analyzer open until you end the boost.";
        }

        OnBoostStateChanged();
    }

    private void SetBoostBusy(bool value)
    {
        _isBoostBusy = value;
        OnBoostStateChanged();
        UpdateCommandStates();
    }

    private void OnBoostStateChanged()
    {
        OnPropertyChanged(nameof(IsBoostActive));
        OnPropertyChanged(nameof(CanEditBoostChecklist));
        OnPropertyChanged(nameof(BoostTargetDisplay));
        UpdateCommandStates();
    }

    /// <summary>Proves the boost's effect: a baseline capture, the boost, then a boosted capture.</summary>
    private async Task BoostBenchmarkAsync()
    {
        if (SelectedCaptureTarget is not { } game)
        {
            return;
        }

        StartNewComparison();
        BoostBenchmarkSummary = "Step 1 of 3: capturing 30 seconds without the boost. Stand still in one spot.";
        if (!await CaptureAsync(BenchmarkStage.Before))
        {
            BoostBenchmarkSummary = $"Boost + Benchmark stopped: {CaptureStatus}";
            return;
        }

        BoostBenchmarkSummary = "Step 2 of 3: starting Game Boost…";
        await StartBoostAsync(game, automatic: false);
        if (!IsBoostActive)
        {
            BoostBenchmarkSummary = "Boost + Benchmark stopped because the boost did not start.";
            return;
        }

        // Give paused services and the new power plan a moment to settle.
        await Task.Delay(TimeSpan.FromSeconds(5), _lifetimeCancellation.Token);
        BoostBenchmarkSummary = "Step 3 of 3: capturing 30 seconds with the boost. Keep the same spot and view.";
        if (!await CaptureAsync(BenchmarkStage.After))
        {
            BoostBenchmarkSummary = $"The boosted capture failed: {CaptureStatus}";
            return;
        }

        BoostBenchmarkSummary = BenchmarkComparison is { } comparison
            ? $"Average FPS {comparison.Before.AverageFps:F1} → {comparison.After.AverageFps:F1} ({comparison.AverageFpsChangeDisplay}) · " +
              $"1% low {comparison.Before.OnePercentLowFps:F1} → {comparison.After.OnePercentLowFps:F1} ({comparison.OnePercentLowChangeDisplay}). " +
              $"{comparison.VerdictTitle}: {comparison.VerdictDetail}" +
              (comparison.Before.PossiblyThermalLimited || comparison.After.PossiblyThermalLimited
                  ? " Warning: a run was possibly thermal-limited, so this difference may come from heat, not the boost."
                  : string.Empty)
            : "Both captures finished but they cannot be compared (different frame measurement or duration).";
        await _logger.LogAsync("INFO", "boost_benchmark", BoostBenchmarkSummary);
    }

    /// <summary>The game picked in Live Monitor / Benchmark wins over automatic detection.</summary>
    private GameProcessInfo? SelectedGame() =>
        SelectedCaptureTarget is { } target
            ? new GameProcessInfo(target.Id, target.Name, target.CpuUsagePercent, target.WorkingSetBytes)
            : null;

    private void SaveSelectedMode()
    {
        try
        {
            _settingsService.Save(_settings);
            StatusMessage = SelectedPerformanceMode == AppliedPerformanceMode
                ? "Selected mode is already active."
                : "Selected mode saved. Press Apply to activate it.";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            StatusMessage = "The selected mode could not be saved. No system setting was changed.";
        }
    }

    private bool CanCapture() =>
        SelectedCaptureTarget is not null
        && File.Exists(PresentMonExecutablePath)
        && !IsScanning
        && !IsApplying
        && !IsRestoring
        && !IsCapturing;

    private void UpdateCaptureTargets()
    {
        int? previousId = SelectedCaptureTarget?.Id;
        ProcessInfo[] currentTargets = PresentMonCaptureService
            .ExcludeLauncherStubs(_allProcesses.Where(PresentMonCaptureService.IsEligibleTarget).ToArray())
            .OrderByDescending(process => process.Category == ProcessCategory.Game)
            .ThenBy(process => process.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (currentTargets.Length == _eligibleCaptureTargets.Count
            && currentTargets.Zip(_eligibleCaptureTargets).All(pair =>
                pair.First.Id == pair.Second.Id
                && pair.First.Name == pair.Second.Name
                && pair.First.Category == pair.Second.Category))
        {
            return;
        }

        _eligibleCaptureTargets = currentTargets;
        FilterCaptureTargets();
        if (SelectedCaptureTarget is null && previousId is null && !IsCapturing)
        {
            // Pick the running game for the user when one is recognized; they can still change it.
            SelectedCaptureTarget = CaptureTargets
                .Where(process => process.Category == ProcessCategory.Game)
                .MaxBy(process => process.WorkingSetBytes);
        }

        if (previousId is not null && _eligibleCaptureTargets.All(process => process.Id != previousId))
        {
            CaptureStatus = "The selected game stopped. Select a running process and capture again.";
        }
    }

    private void FilterCaptureTargets()
    {
        int? previousId = SelectedCaptureTarget?.Id;
        string search = GameSearchText.Trim();
        CaptureTargets = string.IsNullOrEmpty(search)
            ? _eligibleCaptureTargets
            : _eligibleCaptureTargets.Where(process =>
                    process.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                    || process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture).Contains(search, StringComparison.Ordinal))
                .ToArray();

        ProcessInfo? selection = CaptureTargets.FirstOrDefault(process => process.Id == previousId);
        SelectedCaptureTarget = selection;
    }

    private void LoadSelectedComparison()
    {
        string? executable = SelectedCaptureTarget is { } target ? target.Name + ".exe" : null;
        BenchmarkRun[] runs = executable is null
            ? []
            : _benchmarkRuns
                .Where(run => string.Equals(run.GameExecutable, executable, StringComparison.OrdinalIgnoreCase)
                    && run.CapturedAt >= (_settings.ComparisonStartedAt ?? DateTimeOffset.MinValue))
                .ToArray();
        BeforeRuns = BenchmarkRunSet.From(runs.Where(run => run.Stage == BenchmarkStage.Before));
        AfterRuns = BenchmarkRunSet.From(runs.Where(run => run.Stage == BenchmarkStage.After));
        BenchmarkComparison = PCAnalyzer.Benchmarking.BenchmarkComparison.TryCreate(BeforeRuns, AfterRuns);
        ComparisonStatus = BeforeRuns is null
            ? "Stand still in one spot, then capture a before run. Repeat each stage 2-3 times, alternating, for a reliable result."
            : BenchmarkComparison is not null
                ? BenchmarkComparison.VerdictDetail
                : AfterRuns is null
                    ? "Baseline saved. Apply your chosen profile, then capture an after run in the same spot."
                    : "These runs use different frame measurements or durations. Start a new comparison and capture again.";
        UpdateBottleneck(runs.MaxBy(run => run.CapturedAt));
        UpdateCommandStates();
    }

    private void UpdateBottleneck(BenchmarkRun? run)
    {
        if (run is null)
        {
            Bottleneck = null;
            BottleneckSource = "Capture a run to see whether the CPU or the GPU limits your frame rate.";
            return;
        }

        FrameMetrics metrics = _reanalyzedMetrics.TryGetValue(run.CsvPath, out FrameMetrics? cached)
            ? cached
            : run.Metrics;
        Bottleneck = BottleneckAnalysis.From(metrics);
        if (Bottleneck is not null)
        {
            BottleneckSource = $"Latest capture: {run.Stage.ToString().ToLowerInvariant()} run, {run.ProfileDisplay}, {run.CapturedAtDisplay} · {metrics.AverageFps:F0} FPS average";
            return;
        }

        BottleneckSource = "Not enough data: this capture has no GPU busy timing, so no verdict is shown. Capture again with a current PresentMon.";
        if (!_reanalyzedMetrics.ContainsKey(run.CsvPath) && File.Exists(run.CsvPath))
        {
            _ = ReanalyzeCaptureAsync(run);
        }
    }

    /// <summary>
    /// Re-reads a capture saved before CPU/GPU timing was recorded. The raw CSV already
    /// holds those columns, so older runs get a bottleneck verdict without recapturing.
    /// </summary>
    private async Task ReanalyzeCaptureAsync(BenchmarkRun run)
    {
        BottleneckSource = "Reading CPU/GPU timing from the saved capture…";
        try
        {
            _reanalyzedMetrics[run.CsvPath] = await _csvReader.ReadAsync(run.CsvPath, run.ProcessId, CancellationToken.None);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // Remember the failure so the capture is not re-read on every refresh.
            _reanalyzedMetrics[run.CsvPath] = run.Metrics;
        }

        LoadSelectedComparison();
    }

    private void StartNewComparison()
    {
        _settings.ComparisonStartedAt = DateTimeOffset.Now;
        TrySaveSettings();
        LoadSelectedComparison();
        CaptureStatus = "New comparison started. Earlier runs stay in history but no longer count.";
    }

    private bool TrySaveSettings()
    {
        try
        {
            _settingsService.Save(_settings);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task<bool> CaptureAsync(BenchmarkStage stage)
    {
        ProcessInfo? target = SelectedCaptureTarget;
        if (target is null)
        {
            return false;
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token);
        _captureCancellation = cancellation;
        _captureStartedAt = DateTimeOffset.UtcNow;
        _captureSecondsRemaining = PresentMonCaptureService.CaptureSeconds;
        IsCapturing = true;
        _liveCancellation?.Cancel();
        _liveTelemetryTimer.Stop();
        if (LiveMetricsEnabled)
        {
            LiveStatus = "Live counters paused during the benchmark capture.";
        }
        OnPropertyChanged(nameof(CaptureProgressPercent));
        _captureProgressTimer.Start();
        CaptureStatus = $"Capturing {stage.ToString().ToLowerInvariant()} frames for {target.Name}. Keep the same scene visible…";

        try
        {
            // PresentMon is also used by the live panel. Finish stopping that
            // helper before starting a benchmark capture for the same game.
            await _liveTransitionGate.WaitAsync(cancellation.Token);
            try
            {
                await StopLiveMonitorAsync();
            }
            finally
            {
                _liveTransitionGate.Release();
            }

            BenchmarkRun run = await _captureService.CaptureAsync(
                PresentMonExecutablePath,
                target,
                stage,
                AppliedPerformanceMode,
                cancellation.Token);
            _benchmarkHistory.Save(run);
            _benchmarkRuns = _benchmarkHistory.Load();
            LoadSelectedComparison();
            CaptureStatus = $"{stage} capture saved: {run.Metrics.FrameCount:N0} frames, {run.Metrics.AverageFps:F1} average FPS.";
            await _logger.LogAsync("INFO", "benchmark_saved", $"Stage={stage};Frames={run.Metrics.FrameCount}");
            return true;
        }
        catch (OperationCanceledException)
        {
            CaptureStatus = "Capture canceled. No result was saved.";
        }
        catch (Exception exception)
        {
            CaptureStatus = $"Capture failed: {exception.Message}";
            await _logger.LogAsync("ERROR", "benchmark_failed", exception.GetType().Name);
        }
        finally
        {
            _captureProgressTimer.Stop();
            _captureCancellation = null;
            IsCapturing = false;
            RefreshLiveMonitoring();
        }

        return false;
    }

    private void RefreshLiveMonitoring()
    {
        int revision = Interlocked.Increment(ref _liveRevision);
        _ = RefreshLiveMonitoringAsync(revision);
    }

    private async Task RefreshLiveMonitoringAsync(int revision)
    {
        await _liveTransitionGate.WaitAsync();
        try
        {
            await StopLiveMonitorAsync();
            if (revision != _liveRevision || _lifetimeCancellation.IsCancellationRequested)
            {
                return;
            }

            LiveFpsDisplay = "—";
            LiveFps = null;
            LiveFpsBasisDisplay = "Waiting for frames";
            LiveGameRamDisplay = "—";
            LiveGameVramDisplay = "—";
            _lastLiveFrameAt = DateTimeOffset.MinValue;

            if (!LiveMetricsEnabled)
            {
                LiveStatus = "Off. Enable live counters after selecting a running game.";
                return;
            }

            ProcessInfo? target = SelectedCaptureTarget;
            if (target is null)
            {
                LiveStatus = "On. Select a running game to start live counters.";
                return;
            }

            if (!File.Exists(PresentMonExecutablePath))
            {
                LiveStatus = "PresentMon was not found. Expand PresentMon path below and select its console executable.";
                return;
            }

            if (IsCapturing)
            {
                LiveStatus = "Live counters paused during the benchmark capture.";
                return;
            }

            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token);
            _liveCancellation = cancellation;
            LiveStatus = $"Connecting to {target.Name}…";
            _liveTelemetryTimer.Start();
            _liveMonitorTask = RunLiveMonitorAsync(target, PresentMonExecutablePath, cancellation);
            _ = SampleLiveTelemetryAsync();
        }
        catch (Exception exception)
        {
            LiveStatus = $"Live counters could not start: {exception.Message}";
        }
        finally
        {
            _liveTransitionGate.Release();
        }
    }

    private async Task StopLiveMonitorAsync()
    {
        CancellationTokenSource? cancellation = _liveCancellation;
        Task? monitorTask = _liveMonitorTask;
        _liveCancellation = null;
        _liveMonitorTask = null;
        _liveTelemetryTimer.Stop();
        if (cancellation is null)
        {
            return;
        }

        cancellation.Cancel();
        if (monitorTask is not null)
        {
            await monitorTask;
        }

        cancellation.Dispose();
    }

    private async Task RunLiveMonitorAsync(
        ProcessInfo target,
        string presentMonPath,
        CancellationTokenSource cancellation)
    {
        var progress = new Progress<LiveFpsSample>(sample =>
        {
            if (_liveCancellation != cancellation || !LiveMetricsEnabled || IsCapturing)
            {
                return;
            }

            _lastLiveFrameAt = sample.ReceivedAt;
            LiveFpsDisplay = $"{sample.Fps:F0} FPS";
            LiveFps = sample.Fps;
            LiveFpsBasisDisplay = sample.Basis;
            LiveStatus = $"Live counters for {target.Name}. Measurements update while the game renders.";
        });

        try
        {
            await _liveFpsMonitor.RunAsync(presentMonPath, target, progress, cancellation.Token);
            if (_liveCancellation == cancellation)
            {
                LiveStatus = "PresentMon stopped. The game may have closed; refresh and select it again.";
            }
        }
        catch (OperationCanceledException)
        {
            // Turning the feature off or changing games stops only this monitoring helper.
        }
        catch (Exception exception)
        {
            if (_liveCancellation == cancellation)
            {
                LiveStatus = $"Live FPS unavailable: {exception.Message}";
            }

            await _logger.LogAsync("ERROR", "live_fps_failed", exception.GetType().Name);
        }
        finally
        {
            if (_liveCancellation == cancellation)
            {
                _liveTelemetryTimer.Stop();
            }
        }
    }

    private async Task SampleLiveTelemetryAsync()
    {
        if (_liveTelemetryBusy || !LiveMetricsEnabled || IsCapturing || SelectedCaptureTarget is null)
        {
            return;
        }

        _liveTelemetryBusy = true;
        int processId = SelectedCaptureTarget.Id;
        try
        {
            using Process target = Process.GetProcessById(processId);
            LiveGameRamDisplay = ByteSizeFormatter.Format(target.WorkingSet64);
            long? gpuBytes = await Task.Run(() => _gpuMemoryProbe.ReadProcessDedicatedBytes(processId));
            if (LiveMetricsEnabled && !IsCapturing && SelectedCaptureTarget?.Id == processId)
            {
                LiveGameVramDisplay = gpuBytes is { } bytes
                    ? ByteSizeFormatter.Format(bytes)
                    : "Unavailable";
                if (_lastLiveFrameAt != DateTimeOffset.MinValue
                    && DateTimeOffset.UtcNow - _lastLiveFrameAt > TimeSpan.FromSeconds(3))
                {
                    LiveFpsDisplay = "—";
                    LiveFps = null;
                    LiveStatus = "Waiting for visible game frames…";
                }
            }
        }
        catch (Exception)
        {
            // Optional hardware counters must never take down the UI when a driver
            // or performance-counter provider fails unexpectedly.
            if (SelectedCaptureTarget?.Id == processId)
            {
                LiveGameRamDisplay = "Unavailable";
                LiveGameVramDisplay = "Unavailable";
            }
        }
        finally
        {
            _liveTelemetryBusy = false;
        }
    }

    private void UpdateCommandStates()
    {
        _refreshCommand.NotifyCanExecuteChanged();
        _applyCommand.NotifyCanExecuteChanged();
        _restoreCommand.NotifyCanExecuteChanged();
        _captureBeforeCommand.NotifyCanExecuteChanged();
        _captureAfterCommand.NotifyCanExecuteChanged();
        (CancelCaptureCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (NewComparisonCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        _undoAllTweaksCommand?.NotifyCanExecuteChanged();
        _startBoostCommand?.NotifyCanExecuteChanged();
        _endBoostCommand?.NotifyCanExecuteChanged();
        _boostBenchmarkCommand?.NotifyCanExecuteChanged();
        _checkUpdatesCommand?.NotifyCanExecuteChanged();
        _installUpdateCommand?.NotifyCanExecuteChanged();
        foreach (TweakCardViewModel card in TweakCards ?? [])
        {
            card.RefreshCommands();
        }
    }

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
