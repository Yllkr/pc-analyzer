using System.Diagnostics;
using System.Windows;

namespace PCAnalyzer.Services;

public interface IDialogService
{
    bool Confirm(string title, string message);
}

public sealed class MessageBoxDialogService : IDialogService
{
    public bool Confirm(string title, string message) =>
        MessageBox.Show(Application.Current?.MainWindow!, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            == MessageBoxResult.Yes;
}

public static class AdministratorRestart
{
    /// <summary>Starts a new elevated copy of PC Analyzer. Returns false if the user declined the UAC prompt.</summary>
    public static bool TryStartElevated()
    {
        string? path = Environment.ProcessPath;
        if (path is null)
        {
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, Verb = "runas" })?.Dispose();
            return true;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
