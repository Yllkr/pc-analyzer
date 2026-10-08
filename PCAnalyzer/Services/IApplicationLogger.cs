namespace PCAnalyzer.Services;

public interface IApplicationLogger
{
    Task LogAsync(
        string level,
        string eventName,
        string message,
        CancellationToken cancellationToken = default);
}
