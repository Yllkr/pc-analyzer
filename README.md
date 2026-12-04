<p align="center">
  <img src="PCAnalyzer/Assets/AppLogo-256.png" width="96" alt="PC Analyzer logo">
</p>

<h1 align="center">PC Analyzer</h1>

<p align="center">
  A Windows desktop app that finds out <i>why</i> a PC is slow in games, applies reversible fixes,
  and proves the result with real before/after frame measurements.
</p>

<p align="center">
  <img alt="C#" src="https://img.shields.io/badge/C%23-.NET%209-512BD4">
  <img alt="WPF" src="https://img.shields.io/badge/UI-WPF%20%2F%20MVVM-0C54C2">
  <img alt="Windows 11" src="https://img.shields.io/badge/platform-Windows%2011-0078D4">
</p>

![Game Benchmark](docs/screenshots/game-benchmark.png)

## Why

Most "FPS booster" tools change dozens of hidden settings, promise a number, and give no way to
check it or take it back. PC Analyzer works the other way round: it diagnoses first, explains every
change in plain language, saves the exact previous state before touching anything, and measures
the game before and after so the user can see whether a change actually helped.

## Features

- **System health check**: detects RAM running below its rated speed (XMP/EXPO off), a monitor
  below its maximum refresh rate, an outdated GPU driver, power-saving plans, and the state of
  HAGS, Game Mode and Memory Integrity, each with a green / yellow / red status and a one-line fix.
- **Tweaks with one-click undo**: six safe and three advanced optimizations, each showing what it
  does, its honest expected benefit and its current state. The previous value is stored exactly,
  so **Undo** and **Undo all** restore it. Advanced tweaks create a **Windows System Restore point**
  first, through the native `SRSetRestorePoint` API.
- **Game Boost**: pauses chosen background apps and services for a game session, switches to a
  high-performance power plan and raises the game's priority, then restores everything when the
  game closes. The session is saved as it runs, so a crash is recovered on the next launch.
- **Game Benchmark**: 30-second frame captures with PresentMon, average FPS, 1% low and P99
  frametime, averaged over several runs and compared against run-to-run noise, with warnings when
  the scene changed between captures.
- **Bottleneck analysis**: compares GPU busy time with frame time to tell whether a game is
  CPU-bound or GPU-bound, with concrete settings advice.
- **Thermal warning**: samples CPU counters and GPU telemetry during each capture and flags runs
  that were possibly thermal-limited, so a tweak is not wrongly credited or blamed.
- **Live monitor and in-game overlay**: real-time FPS, frametime graph, 1% low, CPU/GPU usage and
  temperatures read directly from Windows ETW present events, shown in a click-through overlay
  that injects nothing into the game (safe with anti-cheat).
- **Auto-update**: the app checks for new versions, downloads, verifies and swaps itself in place.

![Processes](docs/screenshots/processes.png)

## Technical highlights

- **C# / .NET 9 / WPF** with an MVVM structure (view models, async commands, custom controls
  such as a ring gauge and a frametime graph).
- **Real-time ETW tracing** of DXGI, Direct3D 9 and DxgKrnl present events with
  `Microsoft.Diagnostics.Tracing.TraceEvent`, processed on a background thread and pushed to the
  UI at render priority, with an automatic PresentMon fallback.
- **Windows internals**: registry, services, power plans, performance counters (PDH), WMI,
  Win32 window event hooks and the System Restore API, with administrator elevation on demand.
- **Hardware telemetry** through LibreHardwareMonitor and nvidia-smi.
- **Safety by design**: every change is user-initiated, logged and reversible; protected Windows
  processes, anti-cheat, audio and GPU drivers are never touched.
- **Verification suite** (`PCAnalyzer.Verification`) covering tweaks, Game Boost, bottleneck,
  health and thermal rules, plus diagnostic modes for running checks on a real machine.
- Shipped as a **single-file, self-contained executable**.

## Project structure

```text
PCAnalyzer/
  Benchmarking/   PresentMon capture, ETW live frames, bottleneck and thermal analysis
  Boost/          Game Boost session and its policy
  Health/         System health checks
  Optimization/   Tweaks, performance profiles and the undo engine
  Services/       Process monitoring, telemetry, settings, logging, updates
  ViewModels/     MVVM view models and commands
  Controls/       Custom WPF controls
PCAnalyzer.Verification/   Verification tests and diagnostics
```

## Build and run

Requires Windows 11 and the .NET 9 SDK.

```text
dotnet build PCAnalyzer.sln --configuration Release
dotnet run --project PCAnalyzer/PCAnalyzer.csproj
```

Frame capture needs an installed PresentMon console executable. More detail on every feature,
the benchmark method and the safety rules is in [docs/DETAILS.md](docs/DETAILS.md).

---

Copyright © 2026 Laith Alahmady. All rights reserved. The source is shared for viewing only;
see [LICENSE](LICENSE).
