# PC Analyzer — game benchmark prototype

Windows 11 gaming-performance analyzer with read-only monitoring and opt-in,
reversible optimization, built with C#, WPF, and .NET 9.

## Features

- Current total CPU usage
- Used and total physical RAM
- Running process count
- Windows architecture and version
- Persistent performance mode selection
- Separate selected and applied performance modes
- Separate Top CPU and Top Memory process views
- Conservative process classification with protected Windows processes
- Potential gaming-impact application count
- Read-only startup application analyzer
- Cancellable asynchronous scanning that keeps the WPF dispatcher responsive
- Approved optimization plans with typed results and local logging
- Four profiles that each do something different (see **Profiles**), all reversible with Restore
- Desktop-only performance power plan (recognizes custom Ultimate Performance copies and
  recreates a hidden High performance plan when needed)
- Windows Game Mode switched on with the previous value saved
- Above-normal or high CPU priority for the selected game, for that session only
- Recommendation-only background application assessment
- CPU/GPU bottleneck verdict with concrete settings advice from each capture
- Game-specific 30-second frame capture through an installed PresentMon console executable
- Optional, user-controlled in-app live FPS and game/system memory counters
- Per-game dedicated VRAM usage when Windows exposes a usable GPU process counter
- Saved before/after runs with average FPS, P99-based 1% low, and P99 frametime
- Multi-run comparisons that average repeated captures and compare the gain against run-to-run spread
- Scene-change warning when GPU work per frame differs by more than 20% between runs
- Percentage deltas only when runs belong to the same game, duration, and frame-measurement basis
- Optional click-through in-game FPS overlay (borderless/windowed games)
- Searchable game-process picker, capture countdown, clear empty states, and consistent dark navigation

## Profiles

| Profile | Power plan | Game Mode | Selected game's CPU priority |
| --- | --- | --- | --- |
| Maximum FPS | High / Ultimate Performance | On | Above normal |
| Low Latency | High / Ultimate Performance | On | High |
| Stable FPS | Unchanged (PCAnalyzer's change undone) | On | Above normal |
| Balanced | Unchanged (PCAnalyzer's change undone) | On | Normal (PCAnalyzer's change undone) |

The game is the one picked in Live Monitor or Game Benchmark (a recognized running game
is picked automatically). Without a selected game the priority step is skipped.

## Safety

This version does not stop services or user processes, disable security features, or
perform RAM cleaning. Changes happen only when you press **Apply profile**:

- The power plan is switched only on battery-less (desktop) systems. The previous plan
  is saved; a High performance plan that PCAnalyzer had to create is deleted on Restore.
- Game Mode is the per-user `HKCU\Software\Microsoft\GameBar\AutoGameModeEnabled`
  value, the same switch as Settings > Gaming > Game Mode. The previous value is saved.
- The game's priority is raised to Above normal or High, never Realtime, and resets
  when the game exits. Games whose anti-cheat blocks this are reported, not forced.

**Restore** puts back every saved value and leaves alone anything changed outside
PCAnalyzer. None of these steps need administrator rights.
Capturing frames starts PresentMon for the selected process; canceling stops only that
capture helper, never the game. Raw CSV captures and history stay under the user's
local PCAnalyzer application-data folder.

Live counters are **off by default**. Enabling them starts a separate PresentMon
helper for the selected game; disabling them stops that helper. The app never
injects code into the game. The optional FPS overlay is an ordinary topmost,
click-through window positioned over the game; it is shown only while the game is
the foreground window and is hidden during benchmark captures.

PresentMon helpers use fixed trace-session names (`PCAnalyzerCapture`,
`PCAnalyzerLive`) and reclaim or close their session after being stopped, so
killed helpers cannot leak ETW sessions.

## Requirements

- Windows 11
- .NET 9 SDK
- Visual Studio with the .NET desktop development workload, or the .NET CLI
- An installed PresentMon console executable for frame capture (AMD and NVIDIA
  locations are auto-detected when available; otherwise choose the executable)

## Benchmark workflow

1. Launch the game and choose its running process in **Game Benchmark**. Search
   by process name or PID when the list is long; selection is deliberately manual.
   Small launcher stubs that share the game's name are hidden.
2. Stand still in one spot without moving the camera, keep the game in the
   foreground, and select **Capture before**. Keep it rendering for 30 seconds.
3. Apply a performance profile, return to the same spot and view, and select
   **Capture after**.
4. Repeat steps 2–3 two or three times, alternating. Every capture since the last
   **New comparison** is averaged.
5. Review the averaged metrics and the verdict: *Scene changed* (GPU work per frame
   varied more than 20%, so the camera or scene differed), *Indicative only* (fewer
   than two runs per side), *No clear difference* (gain within run-to-run spread), or
   *Consistent difference*.

The 1% low shown here is `1000 / P99 frame interval (ms)`. Displayed-frame
intervals are preferred; if they are unavailable, presented-frame intervals or
CPU frame intervals are used. Current PresentMon CSV columns (`DisplayedTime`
and `FrameTime`) and legacy `MsBetween...` columns are supported. A run must
contain frames spanning most of the capture period; the app
also refuses to compare different measurement bases or materially different
rendering durations. Results
are observational, not proof that the profile alone caused a change; scene,
temperature, shader compilation, and background activity can affect a run.
PresentMon needs administrator rights or membership in the Windows
**Performance Log Users** group (add the account in Computer Management > Local Users
and Groups, then sign out and back in). No result is
fabricated if capture fails or too few frames were recorded.

## Live Monitor

Open **Live Monitor**, select the running game, then enable **Live counters**.
The panel shows rolling FPS, the game's RAM working set, the game's dedicated
VRAM usage, total system RAM use, and system CPU use. The toggle is saved across
app launches and can be switched off at any time. FPS temporarily pauses while
a before/after benchmark capture is running, then resumes. Game VRAM may show
**Unavailable** or an inaccurate value on some GPUs or drivers; it is a Windows
per-process counter, not a device-wide allocation or capacity reading. These
counters appear in PC Analyzer, not on top of the game.

## Build and run

```text
dotnet build PCAnalyzer.sln --configuration Release
dotnet run --project PCAnalyzer/PCAnalyzer.csproj
PCAnalyzer.Verification/bin/Release/net9.0-windows/PCAnalyzer.Verification.exe
```

## Next milestone

Add richer GPU utilization telemetry over time (the bottleneck verdict currently uses
per-capture averages of CPU and GPU busy time).

## Branding

The logo is vector XAML in `PCAnalyzer/Assets/Logo.xaml`. After changing it, run
`powershell -File Tools/build-icon.ps1` to regenerate `AppIcon.ico`.
