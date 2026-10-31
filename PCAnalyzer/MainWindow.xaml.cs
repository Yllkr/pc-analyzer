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
    private HwndSource? _hwndSource;
    private const int HotkeyId = 0x5043;
    private const int WmHotkey = 0x0312;

    public MainWindow()
    {
        InitializeComponent();
        _viewModel = new MainViewModel();
        DataContext = _viewModel;

        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        SourceInitialized += (_, _) =>
        {
            UseDarkTitleBar();
            _hwndSource = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            _hwndSource?.AddHook(WindowMessageHook);
            RegisterOverlayHotkey();
        };
        _viewModel.Overlay.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Models.OverlaySettings.Hotkey))
            {
                RegisterOverlayHotkey();
            }
        };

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
            UnregisterHotKey(new WindowInteropHelper(this).Handle, HotkeyId);
            _overlay?.Close();
            _viewModel.Dispose();
        };
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.OverlayTargetProcessId))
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

        _overlay ??= new OverlayWindow(_viewModel.Live, _viewModel.Overlay);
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

    /// <summary>A system-wide hotkey, so the overlay can be hidden or shown while the game has focus.</summary>
    private void RegisterOverlayHotkey()
    {
        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        UnregisterHotKey(handle, HotkeyId);
        const uint alt = 0x1, control = 0x2, shift = 0x4, noRepeat = 0x4000;
        (uint modifiers, uint key) = _viewModel.Overlay.Hotkey switch
        {
            Models.OverlayHotkey.CtrlShiftO => (control | shift, 0x4Fu),
            Models.OverlayHotkey.CtrlShiftF10 => (control | shift, 0x79u),
            Models.OverlayHotkey.AltF12 => (alt, 0x7Bu),
            _ => (0u, 0u)
        };
        if (key != 0 && !RegisterHotKey(handle, HotkeyId, modifiers | noRepeat, key))
        {
            _viewModel.ReportHotkeyConflict();
        }
    }

    private IntPtr WindowMessageHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmHotkey && wParam.ToInt32() == HotkeyId)
        {
            _overlay?.ToggleHidden();
            handled = true;
        }

        return IntPtr.Zero;
    }

    private void UseDarkTitleBar()
    {
        // DWMWA_USE_IMMERSIVE_DARK_MODE; ignored on Windows builds that lack it.
        int enabled = 1;
        IntPtr handle = new WindowInteropHelper(this).Handle;
        DwmSetWindowAttribute(handle, 20, ref enabled, sizeof(int));
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
