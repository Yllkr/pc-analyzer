using System.IO;
using PCAnalyzer.Models;

namespace PCAnalyzer.Services;

public sealed class ProcessClassificationService : IProcessClassificationService
{
    private static readonly HashSet<string> SystemCritical = new(StringComparer.OrdinalIgnoreCase)
    {
        "Idle", "System", "Registry", "Memory Compression", "smss", "csrss", "wininit",
        "services", "lsass", "winlogon", "svchost", "fontdrvhost", "Wudfhost",
        "MsMpEng", "NisSrv", "MsSense", "SecurityHealthHost", "SgrmBroker"
    };

    private static readonly HashSet<string> WindowsKeep = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "dwm", "sihost", "ctfmon", "RuntimeBroker", "taskhostw", "spoolsv",
        "SearchHost", "SearchIndexer", "ShellExperienceHost", "StartMenuExperienceHost",
        "ApplicationFrameHost", "SecurityHealthService", "SecurityHealthSystray"
    };

    private static readonly HashSet<string> GameLaunchers = new(StringComparer.OrdinalIgnoreCase)
    {
        "steam", "steamwebhelper", "EpicGamesLauncher", "Battle.net", "Battle.net Launcher", "Agent", "RiotClientServices",
        "RiotClientUx", "UbisoftConnect", "upc", "GalaxyClient", "EADesktop", "XboxPcApp", "XboxApp"
    };

    private static readonly HashSet<string> Overlays = new(StringComparer.OrdinalIgnoreCase)
    {
        "Discord", "GameBar", "GameBarFTServer", "NVIDIA Share", "Overwolf", "Medal", "obs64",
        "RivaTunerStatisticsServer", "RadeonSoftware"
    };

    private static readonly HashSet<string> BackgroundUtilities = new(StringComparer.OrdinalIgnoreCase)
    {
        "OneDrive", "Dropbox", "GoogleDriveFS", "Creative Cloud", "CCXProcess", "AdobeIPCBroker",
        "Adobe Desktop Service", "AdobeCollabSync", "Teams", "ms-teams", "Slack", "Zoom"
    };

    private static readonly HashSet<string> UserApplications = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "opera", "brave", "vivaldi", "Code", "devenv", "Spotify",
        "ChatGPT"
    };

    private static readonly HashSet<string> HardwareUtilities = new(StringComparer.OrdinalIgnoreCase)
    {
        "iCUE", "lghub", "lghub_agent", "ArmouryCrate", "ArmouryCrate.UserSessionHelper",
        "LightingService", "MSI.CentralServer", "MSI Center", "NZXT CAM", "SignalRgb",
        "OpenRGB", "NVIDIA App", "nvcontainer"
    };

    private static readonly HashSet<string> KnownGames = new(StringComparer.OrdinalIgnoreCase)
    {
        "RobloxPlayerBeta", "cod", "BlackOps3", "BlackOpsColdWar", "ModernWarfare", "Overwatch",
        "FortniteClient-Win64-Shipping", "VALORANT-Win64-Shipping", "cs2", "r5apex", "r5apex_dx12",
        "GTA5", "GTA5_Enhanced", "RDR2", "eldenring", "Cyberpunk2077", "HogwartsLegacy", "League of Legends",
        "RocketLeague", "FC25", "FC26", "TslGame", "destiny2", "Marvel-Win64-Shipping"
    };

    private static readonly HashSet<string> WallpaperUtilities = new(StringComparer.OrdinalIgnoreCase)
    {
        "wallpaper64", "wallpaper32", "wallpaperservice64", "wallpaperservice32"
    };

    private static readonly HashSet<string> DevelopmentUtilities = new(StringComparer.OrdinalIgnoreCase)
    {
        "copilot-language-server", "ServiceHub.Host.dotnet", "ServiceHub.RoslynCodeAnalysisService"
    };

    private static readonly HashSet<string> SelfProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "PCAnalyzer"
    };

    private readonly string _windowsDirectory = Path.TrimEndingDirectorySeparator(
        Environment.GetFolderPath(Environment.SpecialFolder.Windows));

    public ProcessClassification Classify(string processName, string? executablePath = null)
    {
        string normalizedName = NormalizeName(processName);

        if (SystemCritical.Contains(normalizedName))
        {
            return new(
                ProcessCategory.WindowsSystem,
                ProcessRecommendation.SystemCritical,
                "Core Windows process. It must not be stopped or modified.",
                true);
        }

        if (WindowsKeep.Contains(normalizedName) || IsWindowsPath(executablePath))
        {
            return new(
                ProcessCategory.WindowsSystem,
                ProcessRecommendation.Keep,
                "Windows component. Keep running unless Windows manages it.",
                true);
        }

        if (WallpaperUtilities.Contains(normalizedName))
        {
            return new(
                ProcessCategory.BackgroundUtility,
                ProcessRecommendation.Review,
                "Desktop wallpaper utility, not a game. Review its impact without changing it automatically.",
                true);
        }

        if (KnownGames.Contains(normalizedName))
        {
            return KnownGame();
        }

        if (SelfProcesses.Contains(normalizedName))
        {
            return new(
                ProcessCategory.UserApplication,
                ProcessRecommendation.Keep,
                "PCAnalyzer protects its own process from optimization actions.",
                true);
        }

        if (GameLaunchers.Contains(normalizedName))
        {
            return new(
                ProcessCategory.GameLauncher,
                ProcessRecommendation.PotentialGamingImpact,
                "Game launcher may continue using resources after a game starts.",
                false);
        }

        if (Overlays.Contains(normalizedName)
            || normalizedName.StartsWith("EOSOverlayRenderer", StringComparison.OrdinalIgnoreCase))
        {
            return new(
                ProcessCategory.Overlay,
                ProcessRecommendation.PotentialGamingImpact,
                "Overlay or capture software can affect latency or frame delivery in some games.",
                false);
        }

        // Launchers and overlays also live under game library folders, so the path check
        // only runs after they had a chance to match.
        if (IsKnownGamePath(executablePath) && !IsGameHelper(normalizedName))
        {
            return KnownGame();
        }

        if (BackgroundUtilities.Contains(normalizedName))
        {
            return new(
                ProcessCategory.BackgroundUtility,
                ProcessRecommendation.PotentialGamingImpact,
                "Known background utility that may consume CPU, memory, disk, or network resources.",
                false);
        }

        if (UserApplications.Contains(normalizedName))
        {
            return new(
                ProcessCategory.UserApplication,
                ProcessRecommendation.PotentialGamingImpact,
                "User application that can consume meaningful resources while gaming.",
                false);
        }

        if (HardwareUtilities.Contains(normalizedName))
        {
            return new(
                ProcessCategory.DriverOrHardware,
                ProcessRecommendation.Review,
                "Hardware utility may be required for device features, cooling, lighting, or profiles.",
                true);
        }

        if (DevelopmentUtilities.Contains(normalizedName))
        {
            return new(
                ProcessCategory.BackgroundUtility,
                ProcessRecommendation.Review,
                "Development helper. Treat conservatively and never manage automatically.",
                true);
        }

        return new(
            ProcessCategory.Unknown,
            ProcessRecommendation.Review,
            "Not in the local classification catalog. Review before taking any action.",
            false);
    }

    private static ProcessClassification KnownGame() =>
        new(
            ProcessCategory.Game,
            ProcessRecommendation.Keep,
            "Recognized game process. It is protected from optimization actions.",
            true);

    private static readonly string[] GameHelperPrefixes =
    [
        "CrashReportClient", "UnrealCEFSubProcess", "EpicWebHelper", "CefSharp", "QtWebEngineProcess",
        "UnityCrashHandler", "BEService", "EasyAntiCheat", "vc_redist", "dxsetup"
    ];

    /// <summary>Crash reporters, browser helpers and anti-cheat services shipped inside game folders.</summary>
    private static bool IsGameHelper(string name) =>
        GameHelperPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    private bool IsWindowsPath(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || string.IsNullOrWhiteSpace(_windowsDirectory))
        {
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(executablePath);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        return fullPath.StartsWith(_windowsDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsKnownGamePath(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return false;
        }

        return executablePath.Contains("\\steamapps\\common\\", StringComparison.OrdinalIgnoreCase)
            || executablePath.Contains("\\Epic Games\\", StringComparison.OrdinalIgnoreCase)
            || executablePath.Contains("\\XboxGames\\", StringComparison.OrdinalIgnoreCase)
            || executablePath.Contains("\\GOG Galaxy\\Games\\", StringComparison.OrdinalIgnoreCase)
            || executablePath.Contains("\\Call of Duty\\", StringComparison.OrdinalIgnoreCase)
            || executablePath.Contains("\\Riot Games\\", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeName(string name)
    {
        string trimmed = name.Trim().Trim('"');
        return Path.GetFileNameWithoutExtension(trimmed);
    }
}
