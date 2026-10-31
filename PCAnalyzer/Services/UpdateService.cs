using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace PCAnalyzer.Services;

public sealed record AvailableUpdate(Version Version, string DownloadUrl, string Notes);

/// <summary>
/// Checks the public release feed for a newer PCAnalyzer.exe and installs it in place.
/// A running exe can be renamed on Windows, so the update renames the current file,
/// moves the new one into its place, and starts it. The old copy is deleted on next launch.
/// </summary>
public sealed class UpdateService
{
    /// <summary>Public GitHub repository whose releases carry PCAnalyzer.exe.</summary>
    public const string ReleaseRepository = "Yllkr/pc-analyzer-releases";
    public const string AssetName = "PCAnalyzer.exe";
    private const string OldSuffix = ".old";

    private static readonly HttpClient Http = CreateClient();

    public static Version CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version is { } version
            ? new Version(version.Major, version.Minor, Math.Max(version.Build, 0))
            : new Version(1, 0, 0);

    /// <summary>Returns a newer release, or null when this copy is current. Throws when the feed is unreachable.</summary>
    public async Task<AvailableUpdate?> CheckAsync(CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await Http
            .GetAsync($"https://api.github.com/repos/{ReleaseRepository}/releases/latest", cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        using JsonDocument document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        JsonElement root = document.RootElement;
        string tag = root.GetProperty("tag_name").GetString() ?? string.Empty;
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out Version? version) || version <= CurrentVersion)
        {
            return null;
        }

        foreach (JsonElement asset in root.GetProperty("assets").EnumerateArray())
        {
            if (string.Equals(asset.GetProperty("name").GetString(), AssetName, StringComparison.OrdinalIgnoreCase)
                && asset.GetProperty("browser_download_url").GetString() is { } url
                && url.StartsWith($"https://github.com/{ReleaseRepository}/", StringComparison.OrdinalIgnoreCase))
            {
                string notes = root.TryGetProperty("body", out JsonElement body) ? body.GetString() ?? string.Empty : string.Empty;
                return new AvailableUpdate(version, url, notes);
            }
        }

        return null;
    }

    /// <summary>Downloads the update next to the running exe and swaps it in. Returns the path to start.</summary>
    public async Task<string> InstallAsync(AvailableUpdate update, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        string current = Environment.ProcessPath
            ?? throw new InvalidOperationException("The running executable could not be located.");
        if (!string.Equals(Path.GetFileName(current), AssetName, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Updates install only into the published PCAnalyzer.exe, not a development build.");
        }

        string download = current + ".download";
        using (HttpResponseMessage response = await Http
                   .GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                   .ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            long? total = response.Content.Headers.ContentLength;
            await using Stream source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using FileStream target = File.Create(download);
            byte[] buffer = new byte[81920];
            long received = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                received += read;
                if (total is > 0)
                {
                    progress?.Report((int)(received * 100 / total.Value));
                }
            }
        }

        // A truncated or HTML error download must never replace a working exe.
        byte[] header = new byte[2];
        await using (FileStream check = File.OpenRead(download))
        {
            if (check.Length < 1024 * 1024 || await check.ReadAsync(header, cancellationToken).ConfigureAwait(false) != 2
                || header[0] != (byte)'M' || header[1] != (byte)'Z')
            {
                File.Delete(download);
                throw new InvalidDataException("The downloaded update is not a valid program file.");
            }
        }

        string old = current + OldSuffix;
        File.Delete(old);
        File.Move(current, old);
        try
        {
            File.Move(download, current);
        }
        catch
        {
            File.Move(old, current);
            throw;
        }

        return current;
    }

    /// <summary>Removes the previous version left behind by an update.</summary>
    public static void CleanUpPreviousVersion()
    {
        try
        {
            if (Environment.ProcessPath is { } current)
            {
                File.Delete(current + OldSuffix);
                File.Delete(current + ".download");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Still in use by the exiting copy; the next launch removes it.
        }
    }

    public static void StartNewVersion(string path) =>
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"PCAnalyzer/{CurrentVersion}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }
}
