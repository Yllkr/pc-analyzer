using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using PCAnalyzer.Models;

namespace PCAnalyzer.Services;

public sealed class StartupAnalyzerService(IProcessClassificationService classificationService)
    : IStartupAnalyzerService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupApprovedRunPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string StartupApprovedRun32Path = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32";
    private const string StartupApprovedFolderPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";

    public Task<IReadOnlyList<StartupApp>> AnalyzeAsync(CancellationToken cancellationToken) =>
        Task.Run(() => AnalyzeCore(cancellationToken), cancellationToken);

    private IReadOnlyList<StartupApp> AnalyzeCore(CancellationToken cancellationToken)
    {
        var results = new List<StartupApp>();

        ReadRegistryRunEntries(RegistryHive.CurrentUser, RegistryView.Registry64, "Current user registry", results, cancellationToken);
        ReadRegistryRunEntries(RegistryHive.CurrentUser, RegistryView.Registry32, "Current user registry", results, cancellationToken);
        ReadRegistryRunEntries(RegistryHive.LocalMachine, RegistryView.Registry64, "All users registry", results, cancellationToken);
        ReadRegistryRunEntries(RegistryHive.LocalMachine, RegistryView.Registry32, "All users registry", results, cancellationToken);

        ReadStartupFolder(
            Environment.GetFolderPath(Environment.SpecialFolder.Startup),
            RegistryHive.CurrentUser,
            "Current user startup folder",
            results,
            cancellationToken);
        ReadStartupFolder(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup),
            RegistryHive.LocalMachine,
            "All users startup folder",
            results,
            cancellationToken);

        return results
            .DistinctBy(item => $"{item.Name}|{item.StartupMethod}|{item.Command}", StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(item => item.IsEnabled)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private void ReadRegistryRunEntries(
        RegistryHive hive,
        RegistryView view,
        string method,
        ICollection<StartupApp> results,
        CancellationToken cancellationToken)
    {
        try
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view);
            using RegistryKey? runKey = baseKey.OpenSubKey(RunKeyPath, false);
            if (runKey is null)
            {
                return;
            }

            foreach (string valueName in runKey.GetValueNames())
            {
                cancellationToken.ThrowIfCancellationRequested();
                string command = runKey.GetValue(valueName)?.ToString() ?? string.Empty;
                bool isEnabled = ReadApprovedState(baseKey, valueName, StartupApprovedRunPath, StartupApprovedRun32Path);
                results.Add(CreateStartupApp(valueName, command, method, isEnabled));
            }
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            // Startup analysis is best-effort and strictly read-only.
        }
    }

    private void ReadStartupFolder(
        string folderPath,
        RegistryHive hive,
        string method,
        ICollection<StartupApp> results,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            return;
        }

        try
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
            foreach (string filePath in Directory.EnumerateFiles(folderPath))
            {
                cancellationToken.ThrowIfCancellationRequested();
                // desktop.ini and other hidden system files are folder metadata, not startup apps.
                FileAttributes attributes = File.GetAttributes(filePath);
                if ((attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0
                    || string.Equals(Path.GetFileName(filePath), "desktop.ini", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string fileName = Path.GetFileName(filePath);
                string displayName = Path.GetFileNameWithoutExtension(filePath);
                bool isEnabled = ReadApprovedState(baseKey, fileName, StartupApprovedFolderPath);
                results.Add(CreateStartupApp(displayName, filePath, method, isEnabled));
            }
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            // Startup analysis is best-effort and strictly read-only.
        }
    }

    private StartupApp CreateStartupApp(string name, string command, string method, bool isEnabled)
    {
        string? executablePath = ExtractExecutablePath(command);
        string classificationName = executablePath is null
            ? name
            : Path.GetFileNameWithoutExtension(executablePath);
        ProcessClassification classification = classificationService.Classify(classificationName, executablePath);

        (string gamingRelevance, string recommendation) = DescribeStartupRecommendation(classification);
        return new StartupApp(
            name,
            ReadPublisher(executablePath),
            method,
            isEnabled,
            command,
            classification.Category,
            gamingRelevance,
            recommendation);
    }

    private static bool ReadApprovedState(RegistryKey baseKey, string valueName, params string[] approvedPaths)
    {
        foreach (string approvedPath in approvedPaths)
        {
            using RegistryKey? approvedKey = baseKey.OpenSubKey(approvedPath, false);
            if (approvedKey?.GetValue(valueName) is not byte[] state || state.Length == 0)
            {
                continue;
            }

            // Task Manager writes an even first byte (0x02, 0x06) for enabled entries and an
            // odd one (0x01, 0x03, 0x07) for disabled ones.
            return (state[0] & 0x01) == 0;
        }

        return true;
    }

    private static string? ExtractExecutablePath(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        string expanded = Environment.ExpandEnvironmentVariables(command.Trim());
        string candidate;

        if (expanded.StartsWith('"'))
        {
            int closingQuote = expanded.IndexOf('"', 1);
            candidate = closingQuote > 1 ? expanded[1..closingQuote] : expanded.Trim('"');
        }
        else
        {
            int executableEnd = expanded.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            candidate = executableEnd >= 0 ? expanded[..(executableEnd + 4)] : expanded;
        }

        candidate = candidate.Trim();
        return File.Exists(candidate) ? candidate : null;
    }

    private static string ReadPublisher(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return "Unknown";
        }

        try
        {
            return FileVersionInfo.GetVersionInfo(executablePath).CompanyName is { Length: > 0 } company
                ? company
                : "Unknown";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return "Unknown";
        }
    }

    private static (string GamingRelevance, string Recommendation) DescribeStartupRecommendation(
        ProcessClassification classification) => classification.Category switch
    {
        ProcessCategory.WindowsSystem => ("Windows component", "Keep; Windows or the vendor should manage this entry."),
        ProcessCategory.Game => ("Game related", "Keep if this entry is required by the game."),
        ProcessCategory.GameLauncher => ("Possible background impact", "Review if the launcher is not needed at sign-in."),
        ProcessCategory.Overlay => ("Possible overlay impact", "Review; overlays can affect some games."),
        ProcessCategory.BackgroundUtility => ("Possible background impact", "Review its need during gaming sessions."),
        ProcessCategory.UserApplication => ("Possible background impact", "Review if it does not need to launch with Windows."),
        ProcessCategory.DriverOrHardware => ("Hardware-dependent", "Review carefully; device features may depend on it."),
        _ => ("Unknown", "Identify the publisher and purpose before changing startup behavior.")
    };
}
