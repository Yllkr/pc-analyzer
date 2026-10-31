using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using PCAnalyzer.Benchmarking;
using PCAnalyzer.Health;
using PCAnalyzer.Models;
using PCAnalyzer.Optimization;
using PCAnalyzer.Optimization.Actions;
using PCAnalyzer.Services;

if (args.Length == 3
    && args[0] == "--inspect-capture"
    && int.TryParse(args[2], out int capturePid))
{
    FrameMetrics metrics = await new PresentMonCsvReader().ReadAsync(args[1], capturePid, CancellationToken.None);
    Console.WriteLine($"{metrics.FrameCount} frames; {metrics.AverageFps:F1} average FPS; {metrics.OnePercentLowFps:F1} 1% low; {metrics.MeasuredSeconds:F1}s; {metrics.FrameBasis}");
    return 0;
}

if (args.Length == 3
    && args[0] == "--live-smoke"
    && int.TryParse(args[1], out int livePid))
{
    using Process game = Process.GetProcessById(livePid);
    var target = new ProcessInfo(livePid, game.ProcessName, 0, 0, ProcessCategory.Unknown,
        ProcessRecommendation.Review, "Live smoke test", false);
    var received = new RecordingProgress();
    using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    try
    {
        await new LiveFpsMonitorService().RunAsync(args[2], target, received, cancellation.Token);
    }
    catch (OperationCanceledException)
    {
    }

    Assert(received.Samples.TryPeek(out LiveFpsSample? sample), "No live FPS samples arrived.");
    long? vramBytes = new GpuMemoryProbe().ReadProcessDedicatedBytes(livePid);
    Console.WriteLine($"Live samples: {received.Samples.Count}; latest: {sample?.Fps:F1} FPS ({sample?.Basis}); game dedicated VRAM: {vramBytes?.ToString() ?? "unavailable"} bytes");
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
    ("Live FPS follows frame timing quickly", VerifyRollingFpsAsync)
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

static Task VerifyRollingFpsAsync()
{
    var counter = new RollingFpsCounter();
    for (int index = 0; index < 400; index++)
    {
        counter.Add(1000 / 160d);
    }

    Assert(counter.Fps is { } steady && Math.Abs(steady - 160) < 0.5, "A steady 160 FPS stream was not reported as 160.");

    // Half a second after the game drops to 60 FPS the reading must show it.
    for (int index = 0; index < 32; index++)
    {
        counter.Add(1000 / 60d);
    }

    Assert(counter.Fps is { } dropped && Math.Abs(dropped - 60) < 1, "The reading lagged behind a drop to 60 FPS.");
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

sealed class RecordingProgress : IProgress<LiveFpsSample>
{
    public ConcurrentQueue<LiveFpsSample> Samples { get; } = new();

    public void Report(LiveFpsSample value) => Samples.Enqueue(value);
}
