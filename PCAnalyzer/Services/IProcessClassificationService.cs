using PCAnalyzer.Models;

namespace PCAnalyzer.Services;

public interface IProcessClassificationService
{
    ProcessClassification Classify(string processName, string? executablePath = null);
}
