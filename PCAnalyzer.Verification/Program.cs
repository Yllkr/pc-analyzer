using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using PCAnalyzer.Benchmarking;
using PCAnalyzer.Boost;
using PCAnalyzer.Health;
using PCAnalyzer.Models;
using PCAnalyzer.Optimization;
using PCAnalyzer.Optimization.Actions;
using PCAnalyzer.Optimization.Tweaks;
using PCAnalyzer.Services;

if (args.Length == 3
    && args[0] == "--inspect-capture"
    && int.TryParse(args[2], out int capturePid))
{
    FrameMetrics metrics = await new PresentMonCsvReader().ReadAsync(args[1], capturePid, CancellationToken.None);
    Console.WriteLine($"{metrics.FrameCount} frames; {metrics.AverageFps:F1} average FPS; {metrics.OnePercentLowFps:F1} 1% low; {metrics.MeasuredSeconds:F1}s; {metrics.FrameBasis}");
    return 0;
}

if (args.Length >= 2 && args[0] == "--live-smoke" && int.TryParse(args[1], out int livePid))
{
    // Runs the live pipeline (ETW first, PresentMon fallback) against a process for 10 seconds
    // and reports frames, FPS, delivery latency, and this process's CPU cost.
    var stats = new LiveFrameStats();
    long latencyTicks = 0, latencyMax = 0, frames = 0;
    string source = "none";
    var selector = new LiveFrameSourceSelector(
        [new EtwPresentSource(), new PresentMonStdoutSource(args.Length >= 3 ? args[2] : PresentMonCaptureService.FindInstalledExecutable() ?? "")],
        TimeSpan.FromSeconds(4));
    LiveTelemetry? lastTelemetry = null;
    using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    TimeSpan cpuStart = Process.GetCurrentProcess().TotalProcessorTime;
    var wall = Stopwatch.StartNew();
    Task telemetry = new HardwareTelemetryService().RunAsync(() => livePid, sample => lastTelemetry = sample, cancellation.Token);
    try
    {
        await selector.RunAsync(livePid, frame =>
        {
            stats.Add(frame);
            long delay = Stopwatch.GetTimestamp() - frame.ReceivedTicks;
            Interlocked.Add(ref latencyTicks, delay);
            if (delay > Interlocked.Read(ref latencyMax)) { Interlocked.Exchange(ref latencyMax, delay); }
            Interlocked.Increment(ref frames);
        }, status => source = $"{status.SourceName} ({status.Detail})", cancellation.Token);
    }
    catch (OperationCanceledException)
    {
    }
    catch (Exception exception)
    {
        Console.WriteLine($"Live pipeline failed: {exception.Message}");
    }

    try { await telemetry; } catch (OperationCanceledException) { }
    double cpuPercent = (Process.GetCurrentProcess().TotalProcessorTime - cpuStart).TotalMilliseconds
        / wall.Elapsed.TotalMilliseconds / Environment.ProcessorCount * 100;
    LiveFrameSnapshot snapshot = stats.Snapshot(TimeSpan.FromMilliseconds(100));
    Console.WriteLine($"Source: {source}");
    Console.WriteLine($"Frames: {frames}; FPS {snapshot.Fps:F1}; frametime {snapshot.FrametimeMs:F2} ms; 1% low {snapshot.OnePercentLowFps:F1}");
    if (frames > 0)
    {
        Console.WriteLine($"Present -> app delivery: {latencyTicks * 1000.0 / Stopwatch.Frequency / frames:F1} ms average, {latencyMax * 1000.0 / Stopwatch.Frequency:F1} ms max");
    }

    Console.WriteLine($"Telemetry: {lastTelemetry}");
    Console.WriteLine($"Pipeline CPU cost: {cpuPercent:F2}% of total CPU");
    return 0;
}

if (args.Length == 1 && args[0] == "--restore-point")
{
    Console.WriteLine(RestorePointService.Create("PC Analyzer verification").Message);
    return 0;
}

if (args.Length == 1 && args[0] == "--thermal-smoke")
{
    ThermalAssessment thermal = await new ThermalMonitor().MonitorAsync(Task.Delay(TimeSpan.FromSeconds(8)), CancellationToken.None);
    Console.WriteLine(thermal.Display);
    return 0;
}

if (args.Length == 1 && args[0] == "--health")
{
    foreach (HealthCheckItem item in await new SystemHealthService().RunAsync(CancellationToken.None))
    {
        Console.WriteLine($"[{item.StatusDisplay}] {item.Name}: {item.Finding} -> {item.Fix}");
    }

    HagsCapability? hags = HagsProbe.Query();
    Console.WriteLine($"HAGS probe: {hags?.ToString() ?? "unavailable"}");
    return 0;
}

var tests = new (string Name, Func<Task> Run)[]
{
    ("Settings migrate legacy active mode", VerifyLegacySettingsMigrationAsync),
    ("Selected and applied modes persist separately", VerifySeparateModePersistenceAsync),
    ("Failed action cannot activate a profile", VerifyFailedPlanDoesNotActivateAsync),
    ("Successful evaluation activates only on apply", VerifyExplicitApplyAsync),
    ("Restore removes only captured action state", VerifyRestoreAsync),
    ("Critical and game processes are protected", VerifyProcessProtectionAsync),
    ("Scan cancellation propagates", VerifyScanCancellationAsync),
    ("Power action exposes safe reversible contract", VerifyPowerActionContractAsync),
    ("PresentMon frames produce measured FPS and P99", VerifyPresentMonMetricsAsync),
    ("PresentMon 2 CSV is parsed", VerifyPresentMonV2MetricsAsync),
    ("Benchmark comparison rejects mismatched captures", VerifyBenchmarkComparisonAsync),
    ("Benchmark history survives reload", VerifyBenchmarkHistoryAsync),
    ("Protected games remain available for read-only capture", VerifyCaptureEligibilityAsync),
    ("Launcher stubs are hidden from the game picker", VerifyLauncherStubExclusionAsync),
    ("GPU work per frame is read from captures", VerifyGpuBusyParsingAsync),
    ("Multi-run verdicts flag noise and scene changes", VerifyMultiRunVerdictsAsync),
    ("Bottleneck analysis identifies the limiting part", VerifyBottleneckAnalysisAsync),
    ("Launchers and overlays in game folders are not games", VerifyLauncherClassificationAsync),
    ("Every profile does something different", VerifyProfilesDifferAsync),
    ("Game priority boost applies and restores", VerifyGamePriorityAsync),
    ("First process sample reports real CPU usage", VerifyFirstSampleCpuAsync),
    ("Live FPS and frametime come from frame timestamps", VerifyLiveFrameStatsAsync),
    ("Live FPS reacts within 100 ms of simulated time", VerifyLiveFpsReactionAsync),
    ("Bursty frame delivery gives the same numbers", VerifyLiveBurstsAsync),
    ("Live 1% low uses a rolling window", VerifyLiveOnePercentLowAsync),
    ("Frame source falls back in order", VerifySourceFallbackAsync),
    ("GPU usage sums processes per engine like Task Manager", VerifyGpuUsageAggregationAsync),
    ("Overlay colors follow thresholds", VerifyOverlayThresholdsAsync),
    ("Tweak apply and undo round-trip the exact registry values", VerifyTweakRoundTripAsync),
    ("Tweaks are registered with honest metadata", VerifyTweakCatalogAsync),
    ("Game Boost restores everything it changed", VerifyGameBoostRestoreAsync),
    ("Game Boost never touches protected processes", VerifyGameBoostPolicyAsync),
    ("Process suspend and resume work on a real process", VerifyProcessSuspendAsync),
    ("Bottleneck thresholds follow GPU busy vs frame time", VerifyBottleneckThresholdsAsync),
    ("RAM speed check flags memory below its rated speed", VerifyRamSpeedRuleAsync),
    ("Health rules flag refresh rate, driver age and power saver", VerifyHealthRulesAsync),
    ("Thermal assessment flags throttling and never guesses", VerifyThermalAssessmentAsync)
};

int failures = 0;
foreach ((string name, Func<Task> run) in tests)
{
    try
    {
        await run();
        Console.WriteLine($"PASS  {name}");
    }
    catch (Exception exception)
    {
        failures++;
        Console.WriteLine($"FAIL  {name}: {exception.Message}");
    }
}

Console.WriteLine($"{tests.Length - failures}/{tests.Length} verification checks passed.");
return failures == 0 ? 0 : 1;

static Task VerifyLegacySettingsMigrationAsync()
{
    string directory = CreateTemporaryDirectory();
    try
    {
        File.WriteAllText(
            Path.Combine(directory, "settings.json"),
            """
            {
              "SchemaVersion": 1,
              "ActivePerformanceMode": "MaximumFps"
            }
            """);
        UserSettings settings = new SettingsService(directory).Load();
        Assert(settings.SelectedPerformanceMode == PerformanceMode.MaximumFps, "Selected mode was not migrated.");
        Assert(settings.AppliedPerformanceMode == PerformanceMode.MaximumFps, "Applied mode was not migrated.");
        Assert(settings.SchemaVersion == 2, "Schema version was not migrated.");
        return Task.CompletedTask;
    }
    finally
    {
        Directory.Delete(directory, true);
    }
}

static Task VerifySeparateModePersistenceAsync()
{
    string directory = CreateTemporaryDirectory();
    try
    {
        var service = new SettingsService(directory);
        var settings = new UserSettings
        {
            SelectedPerformanceMode = PerformanceMode.StableFps,
            AppliedPerformanceMode = PerformanceMode.MaximumFps,
            LiveMetricsEnabled = true
        };
        service.Save(settings);
        UserSettings loaded = service.Load();
        Assert(loaded.SelectedPerformanceMode == PerformanceMode.StableFps, "Selected mode did not persist.");
        Assert(loaded.AppliedPerformanceMode == PerformanceMode.MaximumFps, "Applied mode was overwritten by selection.");
    Assert(loaded.LiveMetricsEnabled, "Live counter preference did not persist.");
        return Task.CompletedTask;
    }
    finally
    {
        Directory.Delete(directory, true);
    }
}

static async Task VerifyFailedPlanDoesNotActivateAsync()
{
    var settings = new UserSettings
    {
        SelectedPerformanceMode = PerformanceMode.MaximumFps,
        AppliedPerformanceMode = PerformanceMode.Balanced
    };
    var action = new StubAction("FAIL_ACTION", OptimizationResultStatus.Failed);
    var engine = CreateEngine(settings, action);
    OptimizationPlan plan = new(PerformanceMode.MaximumFps, "Maximum FPS", [action]);

    OptimizationExecutionResult result = await engine.ApplyAsync(
        plan,
        CreateContext(settings, PerformanceMode.MaximumFps),
        null,
        CancellationToken.None);

    Assert(!result.Succeeded, "A failed plan reported success.");
    Assert(settings.AppliedPerformanceMode == PerformanceMode.Balanced, "A failed plan changed the applied mode.");
}

static async Task VerifyExplicitApplyAsync()
{
    var settings = new UserSettings
    {
        SelectedPerformanceMode = PerformanceMode.MaximumFps,
        AppliedPerformanceMode = PerformanceMode.Balanced
    };
    Assert(settings.AppliedPerformanceMode == PerformanceMode.Balanced, "Selection changed applied state before Apply.");

    var action = new StubAction("SAFE_ACTION", OptimizationResultStatus.AlreadyOptimized);
    var engine = CreateEngine(settings, action);
    OptimizationExecutionResult result = await engine.ApplyAsync(
        new OptimizationPlan(PerformanceMode.MaximumFps, "Maximum FPS", [action]),
        CreateContext(settings, PerformanceMode.MaximumFps),
        null,
        CancellationToken.None);

    Assert(result.Succeeded, "A successful plan did not report success.");
    Assert(settings.AppliedPerformanceMode == PerformanceMode.MaximumFps, "Apply did not update the applied mode.");
}

static async Task VerifyRestoreAsync()
{
    var settings = new UserSettings
    {
        AppliedPerformanceMode = PerformanceMode.MaximumFps,
        AppliedOptimizationStates =
        [
            new AppliedOptimizationState(
                "RESTORE_ACTION",
                "before",
                "after",
                DateTimeOffset.Now,
                PerformanceMode.MaximumFps)
        ]
    };
    var action = new StubAction("RESTORE_ACTION", OptimizationResultStatus.Applied);
    var engine = CreateEngine(settings, action);

    IReadOnlyList<OptimizationActionResult> results = await engine.RestoreAllAsync(
        CreateContext(settings, PerformanceMode.MaximumFps),
        null,
        CancellationToken.None);

    Assert(results.All(result => !result.IsFailure), "Restore reported a failure.");
    Assert(action.RestoreCalls == 1, "Restore did not call the captured action exactly once.");
    Assert(settings.AppliedOptimizationStates.Count == 0, "Restored action state was retained.");
    Assert(settings.AppliedPerformanceMode == PerformanceMode.Balanced, "Restore did not return to the conservative profile.");
}

static Task VerifyProcessProtectionAsync()
{
    var service = new ProcessClassificationService();
    ProcessClassification roblox = service.Classify("RobloxPlayerBeta");
    ProcessClassification defender = service.Classify("MsMpEng");
    ProcessClassification self = service.Classify("PCAnalyzer");
    ProcessClassification chatGpt = service.Classify("ChatGPT");
    ProcessClassification copilot = service.Classify("copilot-language-server");
    ProcessClassification wallpaper = service.Classify("wallpaper64", @"C:\Steam\steamapps\common\wallpaper_engine\wallpaper64.exe");

    Assert(roblox.Category == ProcessCategory.Game && roblox.IsProtected, "Roblox was not protected as a game.");
    Assert(defender.Recommendation == ProcessRecommendation.SystemCritical && defender.IsProtected, "Defender was not system-critical.");
    Assert(self.Recommendation == ProcessRecommendation.Keep && self.IsProtected, "PCAnalyzer did not protect itself.");
    Assert(chatGpt.Category == ProcessCategory.UserApplication, "ChatGPT was not classified as a user application.");
    Assert(copilot.Category == ProcessCategory.BackgroundUtility && copilot.IsProtected, "Development helper was not treated conservatively.");
    Assert(wallpaper.Category == ProcessCategory.BackgroundUtility && wallpaper.IsProtected,
        "Wallpaper Engine was incorrectly presented as a game.");
    return Task.CompletedTask;
}

static async Task VerifyScanCancellationAsync()
{
    var scanService = new ScanService(
        new CancelableProcessMonitor(),
        new SystemMonitorService());
    using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));

    try
    {
        await scanService.ScanAsync(cancellation.Token);
        throw new InvalidOperationException("Canceled scan completed instead of throwing cancellation.");
    }
    catch (OperationCanceledException)
    {
    }
}

static async Task VerifyPowerActionContractAsync()
{
    var action = new PowerConfigurationAction();
    var settings = new UserSettings();
    OptimizationAvailability availability = await action.CanApplyAsync(
        CreateContext(settings, PerformanceMode.MaximumFps),
        CancellationToken.None);

    Assert(action.IsPersistent, "Power action is not marked persistent.");
    Assert(action.IsReversible, "Power action is not marked reversible.");
    Assert(action.RiskLevel == OptimizationRiskLevel.Safe, "Power action risk classification changed unexpectedly.");
    Assert(
        availability.CanApply || availability.UnavailableStatus == OptimizationResultStatus.Unsupported,
        "Power detection returned an invalid availability state.");
}

static async Task VerifyPresentMonMetricsAsync()
{
    string directory = CreateTemporaryDirectory();
    try
    {
        string path = Path.Combine(directory, "capture.csv");
        var lines = new List<string> { "ProcessID,Application,MsBetweenPresents,MsBetweenDisplayChange" };
        lines.AddRange(Enumerable.Range(0, 90).Select(_ => "42,\"Example, Game\",5,10"));
        lines.AddRange(Enumerable.Range(0, 10).Select(_ => "42,\"Example, Game\",5,20"));
        lines.Add("43,Other,5,900");
        File.WriteAllLines(path, lines);

        FrameMetrics metrics = await new PresentMonCsvReader().ReadAsync(path, 42, CancellationToken.None);
        Assert(metrics.FrameCount == 100, "Frames from another PID were included.");
        Assert(Math.Abs(metrics.AverageFps - 1000d / 11d) < 0.001, "Average FPS is incorrect.");
        Assert(Math.Abs(metrics.OnePercentLowFps - 50) < 0.001, "P99-equivalent 1% low is incorrect.");
        Assert(metrics.FrameBasis == "Displayed frame intervals", "Displayed intervals were not preferred.");

        lines = ["ProcessID,MsBetweenPresents"];
        lines.AddRange(Enumerable.Range(0, 30).Select(_ => "42,16.6667"));
        File.WriteAllLines(path, lines);
        metrics = await new PresentMonCsvReader().ReadAsync(path, 42, CancellationToken.None);
        Assert(metrics.FrameBasis == "Presented frame intervals", "Presented-frame fallback failed.");
    }
    finally
    {
        Directory.Delete(directory, true);
    }
}

static async Task VerifyPresentMonV2MetricsAsync()
{
    string directory = CreateTemporaryDirectory();
    try
    {
        string path = Path.Combine(directory, "presentmon-2.csv");
        var lines = new List<string>
        {
            "Application,ProcessID,SwapChainAddress,CPUStartTime,FrameTime,DisplayedTime"
        };
        lines.AddRange(Enumerable.Range(0, 90).Select(_ => "Overwatch.exe,32956,0xABC,1.0,12.5,16.6667"));
        lines.AddRange(Enumerable.Range(0, 10).Select(_ => "Overwatch.exe,32956,0xABC,1.0,12.5,20.0000"));
        lines.Add("Overwatch.exe,32956,0xABC,1.0,12.5,NA");
        lines.Add("Other.exe,42,0xDEF,1.0,500,500");
        File.WriteAllLines(path, lines);

        FrameMetrics metrics = await new PresentMonCsvReader().ReadAsync(path, 32956, CancellationToken.None);
        Assert(metrics.FrameCount == 100, "PresentMon 2 displayed frames were not filtered correctly.");
        Assert(metrics.FrameBasis == "Displayed frame intervals", "PresentMon 2 did not use display timing.");
        Assert(Math.Abs(metrics.OnePercentLowFps - 50) < 0.001, "PresentMon 2 P99 calculation failed.");

        lines = ["Application,ProcessID,FrameTime"];
        lines.AddRange(Enumerable.Range(0, 30).Select(_ => "Overwatch.exe,32956,16.6667"));
        File.WriteAllLines(path, lines);
        metrics = await new PresentMonCsvReader().ReadAsync(path, 32956, CancellationToken.None);
        Assert(metrics.FrameBasis == "CPU frame intervals", "PresentMon 2 FrameTime fallback failed.");
    }
    finally
    {
        Directory.Delete(directory, true);
    }
}

static Task VerifyBenchmarkComparisonAsync()
{
    var metrics = new FrameMetrics(1800, 60, 50, 16.67, 20, 30, "Displayed frame intervals");
    DateTimeOffset time = DateTimeOffset.UtcNow;
    var before = new BenchmarkRun(BenchmarkStage.Before, "game.exe", 42, time, 30, PerformanceMode.Balanced, metrics, "before.csv");
    var after = new BenchmarkRun(BenchmarkStage.After, "game.exe", 123, time.AddMinutes(1), 30, PerformanceMode.MaximumFps,
        metrics with { AverageFps = 66, OnePercentLowFps = 55 }, "after.csv");
    BenchmarkComparison? comparison = BenchmarkComparison.TryCreate(before, after);
    if (comparison is null)
    {
        throw new InvalidOperationException("Matching runs did not compare.");
    }
    Assert(Math.Abs(comparison.AverageFpsChangePercent - 10) < 0.001, "FPS improvement is incorrect.");
    Assert(BenchmarkComparison.TryCreate(before, after with { GameExecutable = "other.exe" }) is null,
        "Different games were compared.");
    Assert(BenchmarkComparison.TryCreate(before, after with { CapturedAt = time.AddSeconds(-1) }) is null,
        "An older after run was compared to a new baseline.");
    Assert(BenchmarkComparison.TryCreate(before, after with { Metrics = metrics with { FrameBasis = "Presented frame intervals" } }) is null,
        "Different frame bases were compared.");
    Assert(BenchmarkComparison.TryCreate(before, after with { Metrics = metrics with { MeasuredSeconds = 24 } }) is null,
        "Captures with materially different rendering durations were compared.");
    return Task.CompletedTask;
}

static Task VerifyBenchmarkHistoryAsync()
{
    string directory = CreateTemporaryDirectory();
    try
    {
        var history = new BenchmarkHistoryService(Path.Combine(directory, "history.json"));
        var metrics = new FrameMetrics(1800, 60, 50, 16.67, 20, 30, "Displayed frame intervals");
        var run = new BenchmarkRun(BenchmarkStage.Before, "game.exe", 42, DateTimeOffset.UtcNow,
            30, PerformanceMode.Balanced, metrics, "capture.csv");
        history.Save(run);
        IReadOnlyList<BenchmarkRun> loaded = new BenchmarkHistoryService(Path.Combine(directory, "history.json")).Load();
        Assert(loaded.Count == 1, "Capture was not persisted.");
        Assert(BenchmarkHistoryService.LatestFor(loaded, "GAME.EXE", BenchmarkStage.Before)?.Metrics.FrameCount == 1800,
            "The saved game capture was not found.");
        return Task.CompletedTask;
    }
    finally
    {
        Directory.Delete(directory, true);
    }
}

static Task VerifyCaptureEligibilityAsync()
{
    var game = new ProcessInfo(4242, "SampleGame", 0, 0, ProcessCategory.Game,
        ProcessRecommendation.Keep, "Recognized game", true);
    Assert(PresentMonCaptureService.IsEligibleTarget(game),
        "A game protected from optimization was incorrectly excluded from read-only capture.");
    Assert(!PresentMonCaptureService.IsEligibleTarget(game with { Category = ProcessCategory.WindowsSystem }),
        "A protected Windows process was offered for capture.");
    Assert(!PresentMonCaptureService.IsEligibleTarget(game with { Id = Environment.ProcessId }),
        "PCAnalyzer offered its own process for capture.");
    return Task.CompletedTask;
}

static Task VerifyLauncherStubExclusionAsync()
{
    const long MB = 1024 * 1024;
    var game = new ProcessInfo(20396, "HogwartsLegacy", 0, 10_000 * MB, ProcessCategory.Game,
        ProcessRecommendation.Keep, "Recognized game", true);
    ProcessInfo stub = game with { Id = 12280, WorkingSetBytes = 8 * MB };
    ProcessInfo secondInstance = game with { Id = 30000, WorkingSetBytes = 9_000 * MB };
    ProcessInfo smallApp = game with { Id = 555, Name = "Notepad", WorkingSetBytes = 8 * MB };

    int[] kept = PresentMonCaptureService
        .ExcludeLauncherStubs([stub, game, secondInstance, smallApp])
        .Select(process => process.Id)
        .ToArray();
    Assert(!kept.Contains(stub.Id), "A launcher stub was offered for capture.");
    Assert(kept.Contains(game.Id) && kept.Contains(secondInstance.Id),
        "A real game instance was hidden from capture.");
    Assert(kept.Contains(smallApp.Id), "A small process with a unique name was hidden.");
    return Task.CompletedTask;
}

static async Task VerifyGpuBusyParsingAsync()
{
    string directory = CreateTemporaryDirectory();
    try
    {
        string path = Path.Combine(directory, "gpu.csv");
        var lines = new List<string> { "Application,ProcessID,FrameTime,CPUBusy,GPUBusy,DisplayedTime" };
        lines.AddRange(Enumerable.Range(0, 60).Select(index =>
            $"Game.exe,7,10.0,9.0,{(index % 2 == 0 ? "4.0" : "6.0")},10.0"));
        await File.WriteAllLinesAsync(path, lines);
        FrameMetrics metrics = await new PresentMonCsvReader().ReadAsync(path, 7, CancellationToken.None);
        Assert(metrics.AverageGpuBusyMs is { } gpu && Math.Abs(gpu - 5.0) < 0.001,
            "Average GPU busy time was not read from the capture.");
        Assert(metrics.AverageCpuBusyMs is { } cpu && Math.Abs(cpu - 9.0) < 0.001,
            "Average CPU busy time was not read from the capture.");
        Assert(metrics.AverageCpuFrameTimeMs is { } frame && Math.Abs(frame - 10.0) < 0.001,
            "Average CPU frame time was not read from the capture.");
    }
    finally
    {
        Directory.Delete(directory, true);
    }
}

static Task VerifyMultiRunVerdictsAsync()
{
    DateTimeOffset start = DateTimeOffset.UtcNow;
    int minute = 0;
    BenchmarkRun Run(BenchmarkStage stage, double fps, double gpuBusy) =>
        new(stage, "game.exe", 1, start.AddMinutes(minute++), 30,
            stage == BenchmarkStage.Before ? PerformanceMode.Balanced : PerformanceMode.MaximumFps,
            new FrameMetrics(3000, fps, fps / 4, 1000 / fps, 4000 / fps, 30, "Displayed frame intervals", gpuBusy),
            "capture.csv");

    // The user's real session: a lighter scene in the last run inflated the gain to +75%.
    BenchmarkComparison? scene = BenchmarkComparison.TryCreate(
        new BenchmarkRunSet([Run(BenchmarkStage.Before, 87.3, 5.9)]),
        new BenchmarkRunSet([Run(BenchmarkStage.After, 152.5, 4.3)]));
    Assert(scene?.Verdict == BenchmarkVerdict.SceneChanged, "A 27% GPU workload change was not flagged.");

    BenchmarkComparison? single = BenchmarkComparison.TryCreate(
        new BenchmarkRunSet([Run(BenchmarkStage.Before, 105, 5.7)]),
        new BenchmarkRunSet([Run(BenchmarkStage.After, 112, 5.6)]));
    Assert(single?.Verdict == BenchmarkVerdict.NeedsMoreRuns, "Single runs were treated as conclusive.");

    BenchmarkComparison? noise = BenchmarkComparison.TryCreate(
        new BenchmarkRunSet([Run(BenchmarkStage.Before, 100, 5.7), Run(BenchmarkStage.Before, 110, 5.8)]),
        new BenchmarkRunSet([Run(BenchmarkStage.After, 104, 5.6), Run(BenchmarkStage.After, 112, 5.7)]));
    Assert(noise?.Verdict == BenchmarkVerdict.WithinNoise, "A gain smaller than run-to-run spread was reported as real.");
    Assert(Math.Abs(noise!.Before.AverageFps - 105) < 0.001, "Before runs were not averaged.");

    BenchmarkComparison? real = BenchmarkComparison.TryCreate(
        new BenchmarkRunSet([Run(BenchmarkStage.Before, 100, 5.7), Run(BenchmarkStage.Before, 102, 5.8)]),
        new BenchmarkRunSet([Run(BenchmarkStage.After, 110, 5.6), Run(BenchmarkStage.After, 111, 5.7)]));
    Assert(real?.Verdict == BenchmarkVerdict.Measurable, "A consistent gain beyond the noise was not recognized.");

    BenchmarkComparison? legacy = BenchmarkComparison.TryCreate(
        new BenchmarkRunSet([Run(BenchmarkStage.Before, 100, 5.7) with { Metrics = new FrameMetrics(3000, 100, 25, 10, 40, 30, "Displayed frame intervals") }]),
        new BenchmarkRunSet([Run(BenchmarkStage.After, 160, 4.0)]));
    Assert(legacy is not null && !legacy.SceneLikelyChanged, "Captures without GPU data must not trigger the scene warning.");
    return Task.CompletedTask;
}

static Task VerifyBottleneckAnalysisAsync()
{
    static FrameMetrics Metrics(double frameMs, double? cpuBusy, double? gpuBusy) =>
        new(2600, 1000 / frameMs, 20, frameMs, frameMs * 3, 30, "Displayed frame intervals", gpuBusy, cpuBusy, frameMs);

    // The user's Hogwarts Legacy capture: CPU busy 11.3 of 11.5 ms, GPU busy 5.9 ms.
    BottleneckAnalysis? cpu = BottleneckAnalysis.From(Metrics(11.5, 11.3, 5.9));
    Assert(cpu?.Kind == BottleneckKind.CpuLimited, "A CPU-bound capture was not identified.");
    Assert(Math.Abs(cpu!.GpuOnlyFps - 1000 / 5.9) < 0.01, "The GPU-only FPS ceiling is wrong.");

    Assert(BottleneckAnalysis.From(Metrics(10, 3, 9.6))?.Kind == BottleneckKind.GpuLimited,
        "A GPU-bound capture was not identified.");
    Assert(BottleneckAnalysis.From(Metrics(10, 9.2, 9.4))?.Kind == BottleneckKind.BothLimited,
        "A capture limited by both parts was not identified.");
    Assert(BottleneckAnalysis.From(Metrics(16.7, 6, 7))?.Kind == BottleneckKind.FrameRateCapped,
        "A V-Sync capped capture was blamed on the CPU or GPU.");
    Assert(BottleneckAnalysis.From(Metrics(10, null, null)) is null,
        "A capture without GPU timing produced a bottleneck verdict.");
    Assert(cpu.Tips.Count > 0 && cpu.Summary.Contains("CPU"), "The CPU verdict has no explanation.");
    return Task.CompletedTask;
}

static OptimizationEngine CreateEngine(UserSettings settings, IOptimizationAction action) =>
    new(
        new InMemorySettingsService(settings),
        new NullLogger(),
        new OptimizationActionLibrary([action]));

static Task VerifyLauncherClassificationAsync()
{
    var service = new ProcessClassificationService();
    ProcessClassification launcher = service.Classify(
        "EpicGamesLauncher", @"C:\Program Files (x86)\Epic Games\Launcher\Portal\Binaries\Win64\EpicGamesLauncher.exe");
    ProcessClassification overlay = service.Classify(
        "EOSOverlayRenderer-Win64-Shipping", @"C:\Program Files (x86)\Epic Games\Epic Online Services\EOSOverlayRenderer-Win64-Shipping.exe");
    ProcessClassification crash = service.Classify(
        "CrashReportClient", @"D:\SteamLibrary\steamapps\common\Game\Engine\CrashReportClient.exe");
    ProcessClassification game = service.Classify(
        "HogwartsLegacy", @"D:\SteamLibrary\steamapps\common\Hogwarts Legacy\HogwartsLegacy.exe");

    Assert(launcher.Category == ProcessCategory.GameLauncher, "Epic Games Launcher was classified as a game.");
    Assert(overlay.Category == ProcessCategory.Overlay, "The Epic overlay was classified as a game.");
    Assert(crash.Category != ProcessCategory.Game, "A crash reporter in a game folder was classified as a game.");
    Assert(game.Category == ProcessCategory.Game, "A Steam game was not recognized.");
    ProcessClassification storeCod = service.Classify(
        "cod", @"C:\Program Files\WindowsApps\38985CA0.COREBase_1.0.248.0_x64_ar_5bkah9njm3e9g\cod.exe");
    Assert(storeCod.Category == ProcessCategory.Game, "Call of Duty from the Xbox app was not recognized.");
    return Task.CompletedTask;
}

static Task VerifyProfilesDifferAsync()
{
    var provider = new PerformanceProfileProvider(new OptimizationActionLibrary());
    foreach (PerformanceMode mode in Enum.GetValues<PerformanceMode>())
    {
        OptimizationPlan plan = provider.CreatePlan(mode);
        Assert(plan.Actions.Any(action => action.Id == SessionOptimizerReadinessAction.ActionId),
            $"{mode} cannot set or undo the game priority.");
    }

    Assert(PowerConfigurationAction.UsesPerformanceScheme(PerformanceMode.MaximumFps)
        && PowerConfigurationAction.UsesPerformanceScheme(PerformanceMode.LowLatency)
        && !PowerConfigurationAction.UsesPerformanceScheme(PerformanceMode.StableFps)
        && !PowerConfigurationAction.UsesPerformanceScheme(PerformanceMode.Balanced),
        "Power plan selection per profile changed unexpectedly.");
    Assert(SessionOptimizerReadinessAction.TargetPriority(PerformanceMode.LowLatency) == ProcessPriorityClass.High
        && SessionOptimizerReadinessAction.TargetPriority(PerformanceMode.MaximumFps) == ProcessPriorityClass.AboveNormal
        && SessionOptimizerReadinessAction.TargetPriority(PerformanceMode.StableFps) == ProcessPriorityClass.AboveNormal
        && SessionOptimizerReadinessAction.TargetPriority(PerformanceMode.Balanced) is null,
        "Game priority per profile changed unexpectedly.");
    return Task.CompletedTask;
}

static async Task VerifyGamePriorityAsync()
{
    // A harmless child process stands in for the game.
    using Process stand = Process.Start(new ProcessStartInfo("ping", "-n 30 127.0.0.1")
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true
    })!;
    try
    {
        var settings = new UserSettings();
        var game = new GameProcessInfo(stand.Id, stand.ProcessName, 0, 0);
        var action = new SessionOptimizerReadinessAction();
        var context = new OptimizationContext(PerformanceMode.MaximumFps, SystemSnapshot.Empty, [], game, settings);

        OptimizationActionResult applied = await action.ApplyAsync(context, CancellationToken.None);
        stand.Refresh();
        Assert(applied.Status == OptimizationResultStatus.Applied && applied.AppliedState is not null,
            $"The priority boost was not applied: {applied.Message}");
        Assert(stand.PriorityClass == ProcessPriorityClass.AboveNormal, "The game priority did not change.");

        OptimizationActionResult restored = await action.RestoreAsync(context, applied.AppliedState!, CancellationToken.None);
        stand.Refresh();
        Assert(restored.Status == OptimizationResultStatus.Restored, "The priority restore did not report success.");
        Assert(stand.PriorityClass == ProcessPriorityClass.Normal, "The game priority was not restored.");

        OptimizationActionResult noGame = await action.ApplyAsync(context with { ActiveGame = null }, CancellationToken.None);
        Assert(noGame.Status == OptimizationResultStatus.Skipped, "Missing game did not skip safely.");
    }
    finally
    {
        stand.Kill();
    }
}

static async Task VerifyFirstSampleCpuAsync()
{
    using var busy = new CancellationTokenSource();
    Task spin = Task.Run(() =>
    {
        while (!busy.IsCancellationRequested)
        {
        }
    });
    try
    {
        var monitor = new ProcessMonitorService(new ProcessClassificationService());
        ProcessCollectionSnapshot snapshot = await monitor.SampleAsync(CancellationToken.None);
        ProcessInfo self = snapshot.Processes.Single(process => process.Id == Environment.ProcessId);
        Assert(self.CpuUsagePercent > 0, "The first scan reported 0% CPU for a busy process.");
        Assert(snapshot.Processes.Any(process => process.Name == "explorer" && process.Category == ProcessCategory.WindowsSystem),
            "Executable paths were not resolved for classification.");
    }
    finally
    {
        busy.Cancel();
        await spin;
    }
}

static void Feed(LiveFrameStats stats, ref double clock, double intervalMs, int count)
{
    for (int index = 0; index < count; index++)
    {
        clock += intervalMs;
        stats.Add(new FrameEvent(clock, Stopwatch.GetTimestamp()));
    }
}

static Task VerifyLiveFrameStatsAsync()
{
    var stats = new LiveFrameStats();
    double clock = 0;
    Feed(stats, ref clock, 1000 / 240d, 500);
    LiveFrameSnapshot snapshot = stats.Snapshot(TimeSpan.FromMilliseconds(100));
    Assert(snapshot.Fps is { } fps && Math.Abs(fps - 240) < 0.5, $"A steady 240 FPS stream read {snapshot.Fps:F1}.");
    Assert(snapshot.FrametimeMs is { } ms && Math.Abs(ms - 4.1667) < 0.01, "The latest frametime is wrong.");
    Assert(snapshot.RecentFrametimes.Length == LiveFrameStats.GraphLength, "The graph does not keep the recent frames.");

    // A pause (alt-tab, loading screen) is not a frame.
    clock += 5000;
    stats.Add(new FrameEvent(clock, Stopwatch.GetTimestamp()));
    Assert(stats.Snapshot(TimeSpan.FromMilliseconds(100)).FrametimeMs is { } last && last < 10,
        "A multi-second pause was counted as one huge frame.");
    return Task.CompletedTask;
}

static Task VerifyLiveFpsReactionAsync()
{
    var stats = new LiveFrameStats();
    double clock = 0;
    Feed(stats, ref clock, 1000 / 144d, 600);
    // 100 ms after the game drops to 60 FPS, the Instant reading must already show it.
    Feed(stats, ref clock, 1000 / 60d, 6);
    double? instant = stats.Snapshot(LiveFrameStats.RefreshInterval(FpsRefreshMode.Instant)).Fps;
    Assert(instant is { } now && Math.Abs(now - 60) < 1, $"Instant FPS read {instant:F1} 100 ms after a drop to 60.");
    double? smooth = stats.Snapshot(LiveFrameStats.RefreshInterval(FpsRefreshMode.Smooth)).Fps;
    Assert(smooth > instant, "Smooth mode does not average over a longer window.");
    Assert(stats.Snapshot(TimeSpan.FromMilliseconds(100)).FrametimeMs is { } ft && Math.Abs(ft - 16.667) < 0.01,
        "Frametime did not follow the newest frame.");

    // At very low frame rates the window stretches to keep at least three frames.
    var slow = new LiveFrameStats();
    double slowClock = 0;
    Feed(slow, ref slowClock, 200, 10);
    Assert(slow.Snapshot(TimeSpan.FromMilliseconds(100)).Fps is { } five && Math.Abs(five - 5) < 0.01, "5 FPS was not measured.");
    return Task.CompletedTask;
}

static Task VerifyLiveBurstsAsync()
{
    // PresentMon and ETW deliver frames in clumps; the timestamps, not arrival, decide the numbers.
    var even = new LiveFrameStats();
    var bursty = new LiveFrameStats();
    double clockA = 0, clockB = 0;
    Feed(even, ref clockA, 1000 / 165d, 330);
    for (int burst = 0; burst < 33; burst++)
    {
        Feed(bursty, ref clockB, 1000 / 165d, 10);
    }

    LiveFrameSnapshot a = even.Snapshot(TimeSpan.FromMilliseconds(100));
    LiveFrameSnapshot b = bursty.Snapshot(TimeSpan.FromMilliseconds(100));
    Assert(a.Fps is { } fa && b.Fps is { } fb && Math.Abs(fa - fb) < 0.001 && Math.Abs(fb - 165) < 0.5,
        "Bursty delivery changed the FPS reading.");
    return Task.CompletedTask;
}

static Task VerifyLiveOnePercentLowAsync()
{
    var stats = new LiveFrameStats();
    double clock = 0;
    // 990 frames at 10 ms with 10 spikes of 40 ms: the P99 frame is a spike, so 1% low is 25 FPS.
    for (int index = 0; index < 1000; index++)
    {
        Feed(stats, ref clock, index % 100 == 50 ? 40 : 10, 1);
    }

    Assert(stats.Snapshot(TimeSpan.FromMilliseconds(100)).OnePercentLowFps is { } low && Math.Abs(low - 25) < 0.1,
        "The 1% low did not reflect the spikes.");

    // Ten smooth seconds later the old spikes have left the rolling window.
    Feed(stats, ref clock, 10, 1000);
    Assert(stats.Snapshot(TimeSpan.FromMilliseconds(100)).OnePercentLowFps is { } recovered && Math.Abs(recovered - 100) < 0.1,
        "The 1% low kept spikes older than its rolling window.");
    return Task.CompletedTask;
}

static async Task VerifySourceFallbackAsync()
{
    var statuses = new List<string>();
    int frames = 0;

    // Unavailable → skipped; throwing → next; silent → next after the timeout; last one wins.
    var selector = new LiveFrameSourceSelector(
    [
        new FakeFrameSource("Unavailable", unavailable: "no permission"),
        new FakeFrameSource("Throws", throws: true),
        new FakeFrameSource("Silent"),
        new FakeFrameSource("Works", frames: 5)
    ], TimeSpan.FromMilliseconds(200));
    using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    await selector.RunAsync(1, _ => frames++, status => statuses.Add($"{status.SourceName}:{status.Detail}"), cancellation.Token);
    Assert(frames == 5, "Frames from the working source were not delivered.");
    Assert(statuses.Last().StartsWith("Works:Active", StringComparison.Ordinal), "The active source was not reported.");
    Assert(statuses.Last().Contains("Unavailable: no permission") && statuses.Last().Contains("Throws") && statuses.Last().Contains("Silent"),
        "The fallback reasons were not reported.");

    // The first source that delivers frames is kept; later ones are never started.
    var first = new FakeFrameSource("ETW", frames: 3);
    var second = new FakeFrameSource("PresentMon", frames: 3);
    await new LiveFrameSourceSelector([first, second], TimeSpan.FromMilliseconds(200))
        .RunAsync(1, _ => { }, _ => { }, CancellationToken.None);
    Assert(first.Started && !second.Started, "A working first source was replaced.");
}

static Task VerifyGpuUsageAggregationAsync()
{
    (string, double)[] readings =
    [
        ("pid_100_luid_0x0_0x1_phys_0_eng_0_engtype_3D", 60),
        ("pid_200_luid_0x0_0x1_phys_0_eng_0_engtype_3D", 25),
        ("pid_100_luid_0x0_0x1_phys_0_eng_3_engtype_VideoDecode", 10),
        ("pid_300_luid_0x0_0x2_phys_0_eng_0_engtype_3D", 40)
    ];
    Assert(HardwareTelemetryService.GpuUsageFromEngines(readings) is { } usage && Math.Abs(usage - 85) < 0.001,
        "GPU usage is not the busiest engine summed across processes.");
    Assert(HardwareTelemetryService.GpuUsageFromEngines([]) is null, "Missing GPU counters produced a value.");
    return Task.CompletedTask;
}

static Task VerifyOverlayThresholdsAsync()
{
    Assert(StatThresholds.GpuTemp(86) == StatLevel.Bad && StatThresholds.GpuTemp(85) == StatLevel.Warning
        && StatThresholds.GpuTemp(60) == StatLevel.Good && StatThresholds.GpuTemp(null) == StatLevel.Neutral,
        "GPU temperature colors are wrong (above 85 °C must be red).");
    Assert(StatThresholds.Fps(144) == StatLevel.Good && StatThresholds.Fps(45) == StatLevel.Warning && StatThresholds.Fps(20) == StatLevel.Bad,
        "FPS colors are wrong.");
    Assert(StatThresholds.Frametime(6.9) == StatLevel.Good && StatThresholds.Frametime(50) == StatLevel.Bad, "Frametime colors are wrong.");
    Assert(StatThresholds.CpuTemp(92) == StatLevel.Bad && StatThresholds.CpuUsage(97) == StatLevel.Bad, "CPU colors are wrong.");
    return Task.CompletedTask;
}

static async Task VerifyTweakRoundTripAsync()
{
    string keyPath = $@"Software\PCAnalyzerVerification\{Guid.NewGuid():N}";
    using (RegistryKey key = Registry.CurrentUser.CreateSubKey(keyPath))
    {
        key.SetValue("Existing", 5, RegistryValueKind.DWord);
        key.SetValue("Mask", new byte[] { 1, 2, 3 }, RegistryValueKind.Binary);
    }

    try
    {
        var settings = new UserSettings();
        var tweak = new TestRegistryTweak(keyPath);
        OptimizationEngine engine = new(new InMemorySettingsService(settings), new NullLogger(), new OptimizationActionLibrary([tweak]));
        OptimizationContext context = CreateContext(settings, PerformanceMode.MaximumFps);

        Assert(!(await tweak.DetectAsync(CancellationToken.None)).IsApplied, "The tweak was detected as applied before Apply.");
        OptimizationActionResult applied = await engine.ApplyActionAsync(tweak, context, CancellationToken.None);
        Assert(applied.Status == OptimizationResultStatus.Applied, $"The tweak did not apply: {applied.Message}");
        Assert(settings.AppliedOptimizationStates.Count == 1, "The previous values were not saved for Undo.");
        Assert((await tweak.DetectAsync(CancellationToken.None)).IsApplied, "The applied tweak was not detected.");
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(keyPath)!)
        {
            Assert(key.GetValue("Existing") is 1 && key.GetValue("Added") is "on", "The tweak values were not written.");
        }

        OptimizationActionResult again = await engine.ApplyActionAsync(tweak, context, CancellationToken.None);
        Assert(again.Status == OptimizationResultStatus.AlreadyOptimized, "Re-applying overwrote the saved previous values.");

        IReadOnlyList<OptimizationActionResult> undone = await engine.RestoreAsync(
            context, state => state.ActionId == tweak.Id, null, CancellationToken.None);
        Assert(undone.Single().Status == OptimizationResultStatus.Restored, "Undo did not report success.");
        Assert(settings.AppliedOptimizationStates.Count == 0, "The Undo record was kept after restoring.");
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(keyPath)!)
        {
            Assert(key.GetValue("Existing") is 5, "The original DWORD value was not restored.");
            Assert(key.GetValue("Added") is null, "A value that did not exist before was left behind.");
            Assert(key.GetValue("Mask") is byte[] mask && mask.SequenceEqual(new byte[] { 1, 2, 3 }), "The original binary value was not restored.");
        }

        // A value changed again outside PC Analyzer after Apply is left alone by Undo.
        await engine.ApplyActionAsync(tweak, context, CancellationToken.None);
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(keyPath, true)!)
        {
            key.SetValue("Existing", 9, RegistryValueKind.DWord);
        }

        await engine.RestoreAsync(context, state => state.ActionId == tweak.Id, null, CancellationToken.None);
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(keyPath)!)
        {
            Assert(key.GetValue("Existing") is 9, "Undo overwrote a value the user changed afterwards.");
            Assert(key.GetValue("Added") is null, "Undo skipped values it still owned.");
        }
    }
    finally
    {
        Registry.CurrentUser.DeleteSubKeyTree(keyPath, false);
    }
}

static Task VerifyTweakCatalogAsync()
{
    IReadOnlyList<ITweak> tweaks = new OptimizationActionLibrary().Tweaks;
    Assert(tweaks.Count == 9, $"Expected 9 tweaks, found {tweaks.Count}.");
    Assert(tweaks.All(tweak => tweak.IsReversible && !string.IsNullOrWhiteSpace(tweak.ExpectedBenefit)),
        "Every tweak must be reversible and state its expected benefit.");
    Assert(tweaks.Where(tweak => tweak.RiskLevel == OptimizationRiskLevel.Advanced)
            .All(tweak => !string.IsNullOrWhiteSpace(tweak.TradeOff)),
        "Every Advanced tweak must explain its trade-off.");
    Assert(tweaks.Select(tweak => tweak.Id).Distinct().Count() == tweaks.Count, "Tweak IDs are not unique.");
    Assert(!tweaks.Any(tweak => System.Text.RegularExpressions.Regex.IsMatch(tweak.ExpectedBenefit, @"\+\d+\s*FPS")),
        "A tweak promises a fixed FPS gain.");
    return Task.CompletedTask;
}

static async Task VerifyGameBoostRestoreAsync()
{
    var system = new FakeBoostSystem();
    system.Processes[101] = ("chrome", 1);
    system.Processes[102] = ("chrome", 2);
    system.Processes[201] = ("OneDrive", 3);
    system.RunningServices.UnionWith(["WSearch", "wuauserv"]);
    BoostCandidate[] selected =
    [
        new(BoostItemKind.App, "chrome", "Chrome", "", true, false, [101, 102]),
        new(BoostItemKind.App, "OneDrive", "OneDrive", "", true, false, [201]),
        new(BoostItemKind.App, "audiodg", "Audio", "", true, false, [301]),
        new(BoostItemKind.Service, "WSearch", "Search", "", true, true, []),
        new(BoostItemKind.Service, "wuauserv", "Update", "", true, true, []),
        new(BoostItemKind.Service, "BITS", "BITS", "", true, true, [])
    ];
    system.Processes[301] = ("audiodg", 4);

    BoostSession? persisted = null;
    var service = new GameBoostService(system);
    (BoostSession session, BoostOutcome _) = await service.StartAsync(
        999, "game", selected, value => persisted = value, CancellationToken.None);

    Assert(system.Suspended.SetEquals([101, 102, 201]), "The selected apps were not all paused.");
    Assert(!system.Suspended.Contains(301), "A protected audio process was paused.");
    Assert(!system.RunningServices.Contains("WSearch") && !system.RunningServices.Contains("wuauserv"),
        "The selected running services were not paused.");
    Assert(session.StoppedServices.SequenceEqual(["WSearch", "wuauserv"]), "A service that was not running was recorded as stopped.");
    Assert(persisted == session && session.PowerState is not null && session.PriorityState is not null,
        "The session was not saved with power and priority state.");

    // PID 102 exited and the ID was reused by another program: it must not be resumed.
    system.Processes[102] = ("chrome", 99);
    BoostOutcome ended = await service.EndAsync(session);

    Assert(system.Suspended.SetEquals([102]) && system.ResumedIds.SetEquals([101, 201]),
        "Paused apps were not resumed exactly (or a reused process ID was resumed).");
    Assert(system.RunningServices.SetEquals(["WSearch", "wuauserv"]), "Stopped services were not restarted.");
    Assert(system.PowerRestored && system.PriorityRestored, "Power plan or game priority was not restored.");
    Assert(ended.Failures == 0, "Restore reported failures.");
}

static Task VerifyGameBoostPolicyAsync()
{
    IReadOnlyList<BoostCandidate> candidates = GameBoostPolicy.FindAppCandidates(
        [(1, "chrome"), (2, "chrome"), (3, "EasyAntiCheat"), (4, "explorer"), (5, "cod"), (6, "nvcontainer"), (7, "Spotify"), (8, "notepad")],
        "cod");
    Assert(candidates.Select(candidate => candidate.Key).SequenceEqual(["chrome", "Spotify"]),
        "Game Boost offered something outside its curated list, or a protected process.");
    Assert(candidates.First().ProcessIds.SequenceEqual([1, 2]), "All processes of an app were not grouped.");
    Assert(!candidates.Single(candidate => candidate.Key == "Spotify").SelectedByDefault, "Music players should stay unticked by default.");
    Assert(GameBoostPolicy.IsNeverTouched("vgc") && GameBoostPolicy.IsNeverTouched("audiodg") && GameBoostPolicy.IsNeverTouched("lsass"),
        "Anti-cheat, audio, or system processes are not protected.");
    Assert(GameBoostPolicy.FindServiceCandidates(name => name == "WSearch").Single().RequiresAdministrator,
        "Pausing a service must require administrator rights.");
    return Task.CompletedTask;
}

static Task VerifyProcessSuspendAsync()
{
    using Process stand = Process.Start(new ProcessStartInfo("ping", "-n 30 127.0.0.1")
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true
    })!;
    try
    {
        var system = new WindowsBoostSystem();
        Assert(system.GetProcessStartTicks(stand.Id, stand.ProcessName) is not null, "The process start time could not be read.");
        Assert(system.GetProcessStartTicks(stand.Id, "someone-else") is null, "A process with a different name was accepted.");
        Assert(system.Suspend(stand.Id), "The process could not be suspended.");
        Assert(system.Resume(stand.Id), "The process could not be resumed.");
    }
    finally
    {
        stand.Kill();
    }

    return Task.CompletedTask;
}

static Task VerifyBottleneckThresholdsAsync()
{
    static FrameMetrics Metrics(double frameMs, double? cpuBusy, double? gpuBusy) =>
        new(2000, 1000 / frameMs, 50, frameMs, frameMs * 2, 30, "Displayed frame intervals", gpuBusy, cpuBusy, frameMs);

    Assert(BottleneckAnalysis.From(Metrics(10, null, 9.0))?.Kind == BottleneckKind.GpuLimited,
        "GPU busy at 90% of the frame time must be GPU-bound.");
    Assert(BottleneckAnalysis.From(Metrics(10, null, 8.9))?.Kind == BottleneckKind.Inconclusive,
        "A GPU busy 89% of the frame without CPU data must not be guessed.");
    BottleneckAnalysis? inferred = BottleneckAnalysis.From(Metrics(10, null, 7.4));
    Assert(inferred?.Kind == BottleneckKind.CpuLimited && !inferred.HasCpuData,
        "A GPU clearly waiting (74%) must be CPU-bound even without CPU data.");
    Assert(inferred!.Summary.Contains("frame cap"), "An inferred CPU verdict must mention that a cap could also explain it.");
    Assert(BottleneckAnalysis.From(Metrics(10, 8.5, 5))?.Kind == BottleneckKind.CpuLimited,
        "CPU busy at 85% with an idle GPU must be CPU-bound.");
    Assert(BottleneckAnalysis.From(Metrics(10, 9.5, 9.5))?.Kind == BottleneckKind.BothLimited,
        "Both parts near their limit were not identified.");
    Assert(BottleneckAnalysis.From(Metrics(10, 5, null)) is null, "Missing GPU busy data produced a verdict.");
    Assert(BottleneckAnalysis.From(Metrics(10, 8.5, 5))!.Tips.Any(tip => tip.Contains("Game Boost")),
        "CPU-bound advice does not mention closing background apps / Game Boost.");
    return Task.CompletedTask;
}

static Task VerifyRamSpeedRuleAsync()
{
    Assert(HealthRules.RamSpeed([(6000, 4800), (6000, 4800)]).Status == HealthStatus.Problem,
        "RAM running at 4800 of a rated 6000 MT/s was not flagged.");
    HealthCheckItem slow = HealthRules.RamSpeed([(3600, 2133)]);
    Assert(slow.Fix.Contains("XMP") && slow.Fix.Contains("EXPO"), "The RAM fix does not mention XMP/EXPO.");
    Assert(HealthRules.RamSpeed([(3200, 3200)]).Status == HealthStatus.Good, "RAM at its rated speed was flagged.");
    Assert(HealthRules.RamSpeed([(3200, 3150)]).Status == HealthStatus.Good, "A reading within tolerance was flagged.");
    Assert(HealthRules.RamSpeed([(null, null)]).Status == HealthStatus.Unsupported, "Missing RAM data was not reported as unsupported.");
    Assert(HealthRules.RamSpeed([]).Status == HealthStatus.Unsupported, "No modules was not reported as unsupported.");
    return Task.CompletedTask;
}

static Task VerifyHealthRulesAsync()
{
    Assert(HealthRules.RefreshRate(60, 144).Status == HealthStatus.Problem, "A 144 Hz display at 60 Hz was not flagged.");
    Assert(HealthRules.RefreshRate(144, 144).Status == HealthStatus.Good, "A display at its maximum was flagged.");
    Assert(HealthRules.RefreshRate(null, 144).Status == HealthStatus.Unsupported, "Unknown refresh rate was guessed.");
    var today = new DateTime(2026, 11, 1);
    Assert(HealthRules.DriverAge("GPU", today.AddDays(-200), today).Status == HealthStatus.Warning, "A 200-day-old driver was not flagged.");
    Assert(HealthRules.DriverAge("GPU", today.AddDays(-30), today).Status == HealthStatus.Good, "A recent driver was flagged.");
    Assert(HealthRules.DriverAge("GPU", null, today).Status == HealthStatus.Unsupported, "An unknown driver date was guessed.");
    Assert(HealthRules.PowerMode("Power saver", true, false, false).Status == HealthStatus.Problem, "Power saver was not flagged.");
    Assert(HealthRules.PowerMode("Balanced", false, true, true).Status == HealthStatus.Warning, "Best power efficiency on battery was not flagged.");
    Assert(HealthRules.PowerMode("Balanced", false, false, false).Status == HealthStatus.Good, "Balanced on mains power was flagged.");
    return Task.CompletedTask;
}

static Task VerifyThermalAssessmentAsync()
{
    ThermalSample Sample(double? cpu, double? gpuClock = null, bool? slowdown = null, double? limit = null) =>
        new(cpu, limit, null, null, gpuClock is null ? null : 70, gpuClock, slowdown);

    ThermalAssessment steady = ThermalAssessment.Evaluate(Enumerable.Repeat(Sample(110, 2700, false, 100), 30).ToArray());
    Assert(steady.Status == ThermalStatus.NotLimited, "Steady clocks were flagged as throttling.");

    ThermalSample[] dropping = Enumerable.Range(0, 30).Select(index => Sample(index < 10 ? 110 : 80)).ToArray();
    Assert(ThermalAssessment.Evaluate(dropping).Status == ThermalStatus.PossiblyLimited, "A 27% CPU clock drop was not flagged.");

    ThermalSample[] gpuHot = Enumerable.Range(0, 30).Select(index => Sample(110, 2700, index > 20, 100)).ToArray();
    Assert(ThermalAssessment.Evaluate(gpuHot).Status == ThermalStatus.PossiblyLimited, "GPU thermal slowdown was not flagged.");

    ThermalSample[] limited = Enumerable.Repeat(Sample(110, null, null, 80), 30).ToArray();
    Assert(ThermalAssessment.Evaluate(limited).Status == ThermalStatus.PossiblyLimited, "A CPU performance limit was not flagged.");

    ThermalSample[] none = Enumerable.Repeat(new ThermalSample(null, null, null, null, null, null, null), 30).ToArray();
    Assert(ThermalAssessment.Evaluate(none).Status == ThermalStatus.Unavailable, "Missing thermal data was not reported as unavailable.");
    return Task.CompletedTask;
}

static OptimizationContext CreateContext(UserSettings settings, PerformanceMode mode) =>
    new(mode, SystemSnapshot.Empty, [], null, settings);

static string CreateTemporaryDirectory()
{
    string path = Path.Combine(Path.GetTempPath(), "PCAnalyzerVerification", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(path);
    return path;
}

static void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

sealed class InMemorySettingsService(UserSettings settings) : ISettingsService
{
    public UserSettings Load() => settings;

    public void Save(UserSettings value)
    {
    }
}

sealed class NullLogger : IApplicationLogger
{
    public Task LogAsync(string level, string eventName, string message, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}

sealed class StubAction(string id, OptimizationResultStatus applyStatus) : IOptimizationAction
{
    public int RestoreCalls { get; private set; }

    public string Id => id;
    public string Name => id;
    public string Description => "Verification action";
    public OptimizationRiskLevel RiskLevel => OptimizationRiskLevel.Safe;
    public bool IsPersistent => applyStatus == OptimizationResultStatus.Applied;
    public bool IsReversible => true;

    public Task<OptimizationAvailability> CanApplyAsync(OptimizationContext context, CancellationToken cancellationToken) =>
        Task.FromResult(OptimizationAvailability.Available);

    public Task<OptimizationActionResult> ApplyAsync(OptimizationContext context, CancellationToken cancellationToken) =>
        Task.FromResult(new OptimizationActionResult(Id, Name, RiskLevel, applyStatus, "Verification result"));

    public Task<OptimizationActionResult> RestoreAsync(
        OptimizationContext context,
        AppliedOptimizationState state,
        CancellationToken cancellationToken)
    {
        RestoreCalls++;
        return Task.FromResult(new OptimizationActionResult(
            Id,
            Name,
            RiskLevel,
            OptimizationResultStatus.Restored,
            "Verification restore"));
    }
}

sealed class CancelableProcessMonitor : IProcessMonitorService
{
    public async Task<ProcessCollectionSnapshot> SampleAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        return new ProcessCollectionSnapshot(0, []);
    }
}

sealed class TestRegistryTweak(string keyPath) : RegistryTweak
{
    public override string Id => "TEST_REGISTRY_TWEAK";
    public override string Name => "Verification tweak";
    public override string Description => "Verification only.";
    public override string ExpectedBenefit => "None.";
    public override OptimizationRiskLevel RiskLevel => OptimizationRiskLevel.Safe;

    protected override IReadOnlyList<RegistrySetting> Settings { get; } =
    [
        new(RegistryHive.CurrentUser, keyPath, "Existing", RegistryValueKind.DWord, 1),
        new(RegistryHive.CurrentUser, keyPath, "Added", RegistryValueKind.String, "on"),
        new(RegistryHive.CurrentUser, keyPath, "Mask", RegistryValueKind.Binary, new byte[] { 9, 9 })
    ];
}

sealed class FakeBoostSystem : IBoostSystem
{
    public Dictionary<int, (string Name, long StartTicks)> Processes { get; } = [];
    public HashSet<int> Suspended { get; } = [];
    public HashSet<int> ResumedIds { get; } = [];
    public HashSet<string> RunningServices { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool PowerRestored { get; private set; }
    public bool PriorityRestored { get; private set; }

    public long? GetProcessStartTicks(int processId, string name) =>
        Processes.TryGetValue(processId, out var process) && process.Name == name ? process.StartTicks : null;

    public bool Suspend(int processId) => Suspended.Add(processId);

    public bool Resume(int processId)
    {
        ResumedIds.Add(processId);
        return Suspended.Remove(processId);
    }

    public bool IsServiceRunning(string name) => RunningServices.Contains(name);

    public void StopService(string name) => RunningServices.Remove(name);

    public void StartService(string name) => RunningServices.Add(name);

    public Task<OptimizationActionResult> RaisePowerPlanAsync(CancellationToken cancellationToken) =>
        Task.FromResult(Result("POWER", OptimizationResultStatus.Applied, new AppliedOptimizationState("POWER", "old", "new", DateTimeOffset.Now, PerformanceMode.MaximumFps)));

    public Task<OptimizationActionResult> RestorePowerPlanAsync(AppliedOptimizationState state)
    {
        PowerRestored = state.PreviousValue == "old";
        return Task.FromResult(Result("POWER", OptimizationResultStatus.Restored));
    }

    public Task<OptimizationActionResult> RaiseGamePriorityAsync(int processId, string name, CancellationToken cancellationToken) =>
        Task.FromResult(Result("PRIORITY", OptimizationResultStatus.Applied, new AppliedOptimizationState("PRIORITY", $"{processId}|{name}|Normal", "High", DateTimeOffset.Now, PerformanceMode.LowLatency)));

    public Task<OptimizationActionResult> RestoreGamePriorityAsync(AppliedOptimizationState state)
    {
        PriorityRestored = state.PreviousValue.EndsWith("|Normal", StringComparison.Ordinal);
        return Task.FromResult(Result("PRIORITY", OptimizationResultStatus.Restored));
    }

    private static OptimizationActionResult Result(string id, OptimizationResultStatus status, AppliedOptimizationState? state = null) =>
        new(id, id, OptimizationRiskLevel.Safe, status, id, state);
}

sealed class FakeFrameSource(string name, string? unavailable = null, bool throws = false, int frames = 0) : ILiveFrameSource
{
    public bool Started { get; private set; }

    public string Name => name;

    public string? UnavailableReason => unavailable;

    public async Task RunAsync(int processId, Action<FrameEvent> onFrame, CancellationToken cancellationToken)
    {
        Started = true;
        await Task.Yield();
        if (throws)
        {
            throw new InvalidOperationException("session conflict");
        }

        if (frames == 0)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        for (int index = 1; index <= frames; index++)
        {
            onFrame(new FrameEvent(index * 10, Stopwatch.GetTimestamp()));
        }
    }
}
