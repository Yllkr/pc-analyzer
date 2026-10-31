# PC Analyzer — game benchmark prototype

Windows 11 gaming-performance analyzer, built with C#, WPF, and .NET 9. It explains
*why* a PC is slow, offers strong but fully reversible fixes, and proves the gain with
real before/after frame measurements instead of promising FPS numbers.

## Features

- **System health check** (read-only, top of the Tweaks tab): RAM running below its rated
  speed (enable XMP/EXPO), monitor below its maximum refresh rate, GPU driver older than
  ~6 months, power saver plan or "Best power efficiency" mode, plus HAGS, Game Mode, power
  plan and Memory Integrity status. Each check is green / yellow / red with a one-line fix,
  or "Unsupported" when Windows does not expose the data.
- **Tweaks tab**: cards with what each tweak does, its honest expected benefit, a Safe or
  Advanced badge, the detected current state, and Apply / Undo, plus **Undo all tweaks**.
  - Safe: Windows Game Mode, hardware-accelerated GPU scheduling (skipped when the GPU or
    driver does not support it; restart required), High performance power plan (preferred
    over Ultimate Performance), visual effects "Adjust for best performance", Xbox Game Bar
    background recording off, mouse acceleration ("Enhance pointer precision") off.
  - Advanced: turn off Memory Integrity (VBS/HVCI), disable SysMain and DiagTrack, block
    Microsoft Store background apps.
  - A "Myths we don't include" section explains what is deliberately left out.
- **Game Boost** session mode: pauses the background apps and services you tick (browsers,
  launchers, updaters, sync clients, Windows Search indexing, Windows Update downloads…),
  switches to High performance, and raises the game to High priority; everything is put back
  when the game exits or you end the boost. Optional automatic boost when the chosen game
  starts. **Boost + Benchmark** captures before and after with PresentMon and shows the real
  average FPS and 1% low difference.
- **Bottleneck analysis** for every capture: GPU busy time vs frame time decides GPU-bound or
  CPU-bound, refined by CPU busy time when PresentMon records it, with concrete settings advice.
  Missing columns show "Not enough data"; nothing is fabricated.
- **Thermal throttling warning**: CPU performance counters and (on NVIDIA) nvidia-smi are
  sampled during each capture; runs with clock drops or reported throttling are marked
  "Possibly thermal-limited" so a tweak is not wrongly blamed or credited.
- Current CPU and RAM usage, process count, Windows version, Top CPU and Top Memory process
  views with conservative classification and protected Windows processes
- Four performance profiles (see **Profiles**), all reversible with Restore
- Game-specific 30-second frame capture through an installed PresentMon console executable
- Saved before/after runs with average FPS, P99-based 1% low, and P99 frametime;
  multi-run comparisons that compare the gain against run-to-run spread; scene-change warning
- Optional live FPS, game RAM/VRAM counters, and a click-through in-game FPS overlay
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

PC Analyzer now changes registry values and services, but **only when you press a button**,
and every change is reversible:

- **Every previous value is saved exactly** before a change (including "the value did not
  exist"), in the local settings file, and Undo / Restore puts it back. A value you changed
  again yourself after applying is left alone.
- **Advanced tweaks** show a confirmation dialog with the trade-off, then create a Windows
  **System Restore point** first (Windows skips it if one was made in the last 24 hours, and
  you are told if System Restore is off).
- Tweaks that write to `HKLM` or change services need administrator rights. Without them the
  app offers **Restart as administrator** instead of failing silently.
- Every apply, undo, restore point, and Game Boost start/end is logged to
  `%LOCALAPPDATA%\PCAnalyzer\Logs\application.log`.
- **Game Boost** suspends apps (it never closes them, so nothing is lost) and stops services
  only from a curated list. It never touches Windows system processes, anti-cheat, audio,
  GPU drivers, or the game. The session is saved as it changes, so if PC Analyzer or Windows
  crashes the next launch restores everything; closing the app ends the boost first.
  Resumed processes are matched by ID *and* start time, so a reused process ID is never
  touched.
- Not included on purpose: disabling Windows Defender, disabling Windows Update permanently,
  "Nagle" / TCPNoDelay tweaks, RAM cleaners, and registry "FPS boost" values.

Profiles keep their earlier behaviour: the power plan is switched only on battery-less
(desktop) systems, Game Mode uses the per-user `HKCU\Software\Microsoft\GameBar` value,
and the game's priority is raised to Above normal or High, never Realtime. **Restore** puts
back every value PC Analyzer saved, tweaks included.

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

Diagnostics: `PCAnalyzer.Verification.exe --health` prints the health check for this PC and
`--thermal-smoke` samples the thermal sources for eight seconds.

## Next milestone

GPU clock and temperature data for AMD and Intel GPUs (thermal monitoring currently uses
NVIDIA's nvidia-smi for the GPU side and Windows counters for the CPU).
## Releases and updates

Installed copies check the public `Yllkr/pc-analyzer-releases` repository for a newer
`PCAnalyzer.exe` on start (and from **Check for updates**), then download, verify, and swap it
in place. To ship a new version, run
`powershell -File Tools/publish-release.ps1 -Version 1.2.0 -Notes "What changed"`.

## Branding

The logo is vector XAML in `PCAnalyzer/Assets/Logo.xaml`. After changing it, run
`powershell -File Tools/build-icon.ps1` to regenerate `AppIcon.ico`.
