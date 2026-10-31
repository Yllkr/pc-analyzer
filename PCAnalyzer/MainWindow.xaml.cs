using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;
using PCAnalyzer.ViewModels;

namespace PCAnalyzer;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private OverlayWindow? _overlay;
    private bool _closingAfterBoost;

    public MainWindow()
    {
        InitializeComponent();
        _viewModel = new MainViewModel();
        DataContext = _viewModel;

        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        SourceInitialized += (_, _) => UseDarkTitleBar();

        Loaded += async (_, _) =>
        {
            SyncOverlay();
            await _viewModel.StartAsync();
        };
        Closing += async (_, e) =>
        {
            // A boost must never outlive the app: restore everything, then close for real.
            if (_viewModel.IsBoostActive && !_closingAfterBoost)
            {
                e.Cancel = true;
                _closingAfterBoost = true;
                await _viewModel.EndBoostForExitAsync();
                Close();
            }
        };
        Closed += (_, _) =>
        {
            _overlay?.Close();
            _viewModel.Dispose();
        };
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.OverlayTargetProcessId) or nameof(MainViewModel.LiveFps))
        {
            SyncOverlay();
        }
    }

    private void SyncOverlay()
    {
        if (_viewModel.OverlayTargetProcessId is not { } processId)
        {
            _overlay?.Close();
            _overlay = null;
            return;
        }

        _overlay ??= new OverlayWindow();
        _overlay.SetReading(_viewModel.LiveFps);
        _overlay.Track(processId);
    }

    private void BrowsePresentMon_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select PresentMon console executable",
            Filter = "Executable files (*.exe)|*.exe",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) == true)
        {
            _viewModel.PresentMonExecutablePath = dialog.FileName;
        }
    }

    private void UseDarkTitleBar()
    {
        // DWMWA_USE_IMMERSIVE_DARK_MODE; ignored on Windows builds that lack it.
        int enabled = 1;
        IntPtr handle = new WindowInteropHelper(this).Handle;
        DwmSetWindowAttribute(handle, 20, ref enabled, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
