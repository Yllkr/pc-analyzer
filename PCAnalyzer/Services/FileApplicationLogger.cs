using System.IO;

namespace PCAnalyzer.Services;

public sealed class FileApplicationLogger : IApplicationLogger
{
    private readonly string _logDirectory;
    private readonly string _logPath;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public FileApplicationLogger()
    {
        _logDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PCAnalyzer",
            "Logs");
        _logPath = Path.Combine(_logDirectory, "application.log");
    }

    public async Task LogAsync(
        string level,
        string eventName,
        string message,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                Directory.CreateDirectory(_logDirectory);
                string line = $"{DateTimeOffset.Now:O}\t{level}\t{eventName}\t{message}{Environment.NewLine}";
                await File.AppendAllTextAsync(_logPath, line, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _writeGate.Release();
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            // Logging must never interrupt monitoring or optimization.
        }
    }
}
