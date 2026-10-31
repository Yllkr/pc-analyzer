namespace PCAnalyzer.Boost;

public enum BoostItemKind
{
    App,
    Service
}

/// <summary>Something Game Boost may pause, shown in the checklist before boosting.</summary>
public sealed record BoostCandidate(
    BoostItemKind Kind,
    string Key,
    string DisplayName,
    string Reason,
    bool SelectedByDefault,
    bool RequiresAdministrator,
    IReadOnlyList<int> ProcessIds);

/// <summary>
/// The curated lists behind Game Boost. Only programs named here are ever offered, and the
/// never-touch list always wins, so system processes, anti-cheat, audio, and GPU drivers are safe.
/// </summary>
public static class GameBoostPolicy
{
    private sealed record AppRule(string DisplayName, string Reason, bool SelectedByDefault);

    private sealed record ServiceRule(string DisplayName, string Reason, bool SelectedByDefault);

    private static readonly Dictionary<string, AppRule> Apps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["chrome"] = new("Google Chrome", "Browser tabs keep running scripts and video in the background.", true),
        ["msedge"] = new("Microsoft Edge", "Browser tabs keep running scripts and video in the background.", true),
        ["firefox"] = new("Firefox", "Browser tabs keep running scripts and video in the background.", true),
        ["opera"] = new("Opera", "Browser tabs keep running scripts in the background.", true),
        ["opera_gx"] = new("Opera GX", "Browser tabs keep running scripts in the background.", true),
        ["brave"] = new("Brave", "Browser tabs keep running scripts in the background.", true),
        ["vivaldi"] = new("Vivaldi", "Browser tabs keep running scripts in the background.", true),
        ["OneDrive"] = new("OneDrive", "Sync can upload and hash files mid-game.", true),
        ["Dropbox"] = new("Dropbox", "Sync can upload and hash files mid-game.", true),
        ["GoogleDriveFS"] = new("Google Drive", "Sync can upload and hash files mid-game.", true),
        ["Creative Cloud"] = new("Adobe Creative Cloud", "Updater and sync agent.", true),
        ["CCXProcess"] = new("Adobe CCX", "Adobe background helper.", true),
        ["AdobeIPCBroker"] = new("Adobe IPC Broker", "Adobe background helper.", true),
        ["EpicGamesLauncher"] = new("Epic Games Launcher", "Downloads updates in the background. Leave it if the game came from Epic.", false),
        ["EADesktop"] = new("EA app", "Downloads updates in the background. Leave it if the game came from EA.", false),
        ["UbisoftConnect"] = new("Ubisoft Connect", "Downloads updates in the background. Leave it if the game came from Ubisoft.", false),
        ["upc"] = new("Ubisoft Connect", "Downloads updates in the background. Leave it if the game came from Ubisoft.", false),
        ["GalaxyClient"] = new("GOG Galaxy", "Downloads updates in the background.", false),
        ["Spotify"] = new("Spotify", "Keep it if you listen to music while playing.", false),
        ["Teams"] = new("Microsoft Teams", "Chat client that polls and syncs.", true),
        ["ms-teams"] = new("Microsoft Teams", "Chat client that polls and syncs.", true),
        ["Slack"] = new("Slack", "Chat client that polls and syncs.", true),
        ["Zoom"] = new("Zoom", "Meeting client running in the background.", true),
        ["Code"] = new("Visual Studio Code", "Editor extensions can index files in the background.", false),
        ["ChatGPT"] = new("ChatGPT", "Desktop app running in the background.", false),
        ["GoogleUpdate"] = new("Google Updater", "Checks for and downloads updates.", true),
        ["MicrosoftEdgeUpdate"] = new("Edge Updater", "Checks for and downloads updates.", true),
        ["AdobeARM"] = new("Adobe Updater", "Checks for and downloads updates.", true),
        ["OfficeClickToRun"] = new("Office updater", "Downloads Office updates.", false)
    };

    private static readonly Dictionary<string, ServiceRule> Services = new(StringComparer.OrdinalIgnoreCase)
    {
        ["WSearch"] = new("Windows Search indexing", "Indexing reads the disk heavily after file changes.", true),
        ["wuauserv"] = new("Windows Update", "Pauses update downloads and installs while you play.", true),
        ["BITS"] = new("Background Intelligent Transfer", "Pauses background downloads used by Windows Update and apps.", true),
        ["DoSvc"] = new("Delivery Optimization", "Stops sharing and downloading updates with other PCs.", true),
        ["SysMain"] = new("SysMain (Superfetch)", "Stops app preloading from touching the disk.", false),
        ["DiagTrack"] = new("Telemetry (DiagTrack)", "Stops diagnostic data collection and upload.", true),
        ["Spooler"] = new("Print Spooler", "Stop it only if you will not print while playing.", false),
        ["MapsBroker"] = new("Downloaded Maps Manager", "Stops offline map updates.", true)
    };

    /// <summary>Never suspended or stopped, even if a rule above matched by mistake.</summary>
    private static readonly HashSet<string> NeverTouch = new(StringComparer.OrdinalIgnoreCase)
    {
        // Windows
        "System", "Registry", "smss", "csrss", "wininit", "winlogon", "services", "lsass", "svchost", "dwm",
        "explorer", "fontdrvhost", "sihost", "ctfmon", "MsMpEng", "NisSrv", "SecurityHealthService",
        // Anti-cheat
        "EasyAntiCheat", "EasyAntiCheat_EOS", "BEService", "BEService_x64", "vgc", "vgtray", "FACEIT", "faceitservice",
        "EAAntiCheat.GameServiceLauncher", "EAAntiCheat.GameService", "Randgrid", "atvi-randgrid_sr", "PnkBstrA", "PnkBstrB",
        "xigncode", "nProtect", "GameGuard", "mhyprot",
        // Audio
        "audiodg", "Audiosrv", "AudioEndpointBuilder", "voicemeeter", "voicemeeterpro", "voicemeeter8", "NVIDIA Broadcast",
        "SteelSeriesSonar", "SteelSeriesGG", "RtkAudUService64", "WavesSvc64",
        // GPU drivers and their containers
        "nvcontainer", "NVDisplay.Container", "nvsphelper64", "NVIDIA Overlay", "RadeonSoftware", "amdow", "AMDRSServ",
        "atieclxx", "atiesrxx", "igfxEM", "IntelGraphicsSoftware",
        // This app
        "PCAnalyzer", "PresentMon-x64", "PresentMon_x64"
    };

    public static bool IsNeverTouched(string name) => NeverTouch.Contains(name);

    public static IReadOnlyList<BoostCandidate> FindAppCandidates(
        IEnumerable<(int ProcessId, string Name)> processes,
        string? gameName)
    {
        return processes
            .Where(process => Apps.ContainsKey(process.Name)
                && !IsNeverTouched(process.Name)
                && !string.Equals(process.Name, gameName, StringComparison.OrdinalIgnoreCase))
            .GroupBy(process => process.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                AppRule rule = Apps[group.Key];
                return new BoostCandidate(
                    BoostItemKind.App,
                    group.Key,
                    rule.DisplayName,
                    rule.Reason,
                    rule.SelectedByDefault,
                    false,
                    group.Select(process => process.ProcessId).ToArray());
            })
            .OrderBy(candidate => candidate.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static IReadOnlyList<BoostCandidate> FindServiceCandidates(Func<string, bool> isRunning) =>
        Services
            .Where(service => !IsNeverTouched(service.Key) && isRunning(service.Key))
            .Select(service => new BoostCandidate(
                BoostItemKind.Service,
                service.Key,
                service.Value.DisplayName,
                service.Value.Reason,
                service.Value.SelectedByDefault,
                true,
                []))
            .ToArray();

    public static IEnumerable<string> CuratedServiceNames => Services.Keys;
}
