using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using PCAnalyzer.Models;
using PCAnalyzer.ViewModels;

namespace PCAnalyzer;

/// <summary>
/// A click-through stats overlay drawn above the game's window, like RTSS. Nothing is injected
/// into the game: this is an ordinary topmost window, so it shows over borderless and windowed
/// games but not over exclusive fullscreen. It follows the game through Windows event hooks
/// (foreground and window-move events) instead of polling.
/// </summary>
public partial class OverlayWindow : Window
{
    private const int EdgeOffset = 14;
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x20;
    private const int WsExToolWindow = 0x80;
    private const int WsExLayered = 0x80000;
    private const int WsExNoActivate = 0x8000000;
    private const uint SwpNoSize = 0x1;
    private const uint SwpNoActivate = 0x10;
    private const uint EventSystemForeground = 0x0003;
    private const uint EventSystemMinimizeStart = 0x0016;
    private const uint EventSystemMinimizeEnd = 0x0017;
    private const uint EventObjectLocationChange = 0x800B;
    private const uint WinEventOutOfContext = 0x0000;
    private const uint WinEventSkipOwnProcess = 0x0002;
    private const int ObjIdWindow = 0;
    private static readonly IntPtr HwndTopmost = new(-1);

    private static readonly Brush GoodBrush = Frozen(Color.FromRgb(0x55, 0xD6, 0x7A));
    private static readonly Brush WarningBrush = Frozen(Color.FromRgb(0xF5, 0xC4, 0x51));
    private static readonly Brush BadBrush = Frozen(Color.FromRgb(0xF2, 0x6D, 0x6D));

    private readonly LiveMonitorViewModel _live;
    private readonly OverlaySettings _settings;
    private readonly WinEventDelegate _hookCallback;
    private readonly DispatcherTimer _safetyTimer;
    private IntPtr _foregroundHook;
    private IntPtr _locationHook;
    private Brush _textBrush = Brushes.White;
    private int _processId;
    private IntPtr _gameWindow;
    private bool _hiddenByHotkey;

    public OverlayWindow(LiveMonitorViewModel live, OverlaySettings settings)
    {
        InitializeComponent();
        _live = live;
        _settings = settings;
        _hookCallback = OnWinEvent;
        // Only a slow safety net for games that recreate their window; movement is event-driven.
        _safetyTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _safetyTimer.Tick += (_, _) => FollowGame();

        _live.FrameUpdated += UpdateFrame;
        _live.TelemetryUpdated += UpdateTelemetry;
        _settings.PropertyChanged += Settings_PropertyChanged;
        SourceInitialized += (_, _) => MakeClickThrough();
        SizeChanged += (_, _) => FollowGame();
        Closed += (_, _) =>
        {
            _safetyTimer.Stop();
            Unhook();
            _live.FrameUpdated -= UpdateFrame;
            _live.TelemetryUpdated -= UpdateTelemetry;
            _settings.PropertyChanged -= Settings_PropertyChanged;
        };

        ApplySettings();
        UpdateFrame();
        UpdateTelemetry();
    }

    public void Track(int processId)
    {
        if (_processId != processId)
        {
            _processId = processId;
            _gameWindow = IntPtr.Zero;
            Unhook();
            _foregroundHook = SetWinEventHook(EventSystemForeground, EventSystemForeground, IntPtr.Zero,
                _hookCallback, 0, 0, WinEventOutOfContext | WinEventSkipOwnProcess);
            _locationHook = SetWinEventHook(EventSystemMinimizeStart, EventObjectLocationChange, IntPtr.Zero,
                _hookCallback, (uint)processId, 0, WinEventOutOfContext);
        }

        _safetyTimer.Start();
        FollowGame();
    }

    /// <summary>The global hotkey toggles visibility without turning the overlay setting off.</summary>
    public void ToggleHidden()
    {
        _hiddenByHotkey = !_hiddenByHotkey;
        FollowGame();
    }

    private void UpdateFrame()
    {
        FpsText.Text = _live.FpsDisplay;
        Paint(FpsText, StatThresholds.Fps(_live.Fps));
        LowText.Text = _live.OnePercentLowDisplay;
        Paint(LowText, StatThresholds.Fps(_live.OnePercentLow));
        FrametimeText.Text = _live.FrametimeDisplay;
        Paint(FrametimeText, StatThresholds.Frametime(_live.Frametime));
        if (_settings.ShowGraph)
        {
            Graph.Values = _live.Frametimes;
        }
    }

    private void UpdateTelemetry()
    {
        Services.LiveTelemetry? telemetry = _live.Telemetry;
        CpuText.Text = _live.CpuDisplay;
        Paint(CpuText, StatThresholds.CpuUsage(telemetry?.CpuPercent));
        GpuText.Text = _live.GpuDisplay;
        Paint(GpuText, StatLevel.Neutral);
        CpuTempText.Text = _live.CpuTempDisplay;
        Paint(CpuTempText, StatThresholds.CpuTemp(telemetry?.CpuTempCelsius));
        GpuTempText.Text = _live.GpuTempDisplay;
        Paint(GpuTempText, StatThresholds.GpuTemp(telemetry?.GpuTempCelsius));
        RamText.Text = telemetry?.RamUsedBytes is { } used ? ByteSizeFormatter.Format(used) : "N/A";
        Paint(RamText, StatThresholds.RamUsage(telemetry is { RamUsedBytes: { } u, RamTotalBytes: > 0 and var t } ? u * 100.0 / t : null));
        VramText.Text = _live.GameVramDisplay;
        Paint(VramText, StatLevel.Neutral);
        UpdateFrame();
    }

    private void Paint(TextBlock text, StatLevel level) =>
        text.Foreground = level switch
        {
            StatLevel.Good => GoodBrush,
            StatLevel.Warning => WarningBrush,
            StatLevel.Bad => BadBrush,
            _ => _textBrush
        };

    private void Settings_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        ApplySettings();
        UpdateTelemetry();
        FollowGame();
    }

    private void ApplySettings()
    {
        Show(FpsLabel, FpsText, _settings.ShowFps);
        Show(LowLabel, LowText, _settings.ShowOnePercentLow);
        Show(FrametimeLabel, FrametimeText, _settings.ShowFrametime);
        Show(CpuLabel, CpuText, _settings.ShowCpuUsage);
        Show(GpuLabel, GpuText, _settings.ShowGpuUsage);
        Show(CpuTempLabel, CpuTempText, _settings.ShowCpuTemp);
        Show(GpuTempLabel, GpuTempText, _settings.ShowGpuTemp);
        Show(RamLabel, RamText, _settings.ShowRam);
        Show(VramLabel, VramText, _settings.ShowVram);
        Graph.Visibility = _settings.ShowGraph ? Visibility.Visible : Visibility.Collapsed;
        RootScale.ScaleX = RootScale.ScaleY = _settings.Scale;
        Opacity = _settings.Opacity;
        try
        {
            _textBrush = Frozen((Color)ColorConverter.ConvertFromString(_settings.TextColor));
        }
        catch (FormatException)
        {
            _textBrush = Brushes.White;
        }
    }

    private static void Show(UIElement label, UIElement value, bool visible)
    {
        Visibility visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        label.Visibility = visibility;
        value.Visibility = visibility;
    }

    private void OnWinEvent(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (eventType == EventObjectLocationChange && (idObject != ObjIdWindow || (hwnd != _gameWindow && _gameWindow != IntPtr.Zero)))
        {
            return;
        }

        FollowGame();
    }

    private void MakeClickThrough()
    {
        IntPtr handle = new WindowInteropHelper(this).Handle;
        int style = GetWindowLong(handle, GwlExStyle);
        SetWindowLong(handle, GwlExStyle,
            style | WsExTransparent | WsExLayered | WsExToolWindow | WsExNoActivate);
    }

    private void FollowGame()
    {
        if (_processId == 0)
        {
            return;
        }

        if (_gameWindow == IntPtr.Zero || !IsWindow(_gameWindow))
        {
            _gameWindow = FindGameWindow(_processId);
        }

        // Only show while the game is in front, so the overlay never floats over the desktop
        // or over PC Analyzer itself.
        IntPtr foreground = GetForegroundWindow();
        GetWindowThreadProcessId(foreground, out uint foregroundProcessId);
        if (foregroundProcessId == _processId && foreground != _gameWindow)
        {
            // Some engines render in a window .NET does not report as the main window.
            _gameWindow = foreground;
        }

        bool gameInFront = _gameWindow != IntPtr.Zero && foregroundProcessId == _processId && !IsIconic(_gameWindow);
        if (_hiddenByHotkey || !gameInFront || !GetWindowRect(_gameWindow, out NativeRect bounds))
        {
            if (IsVisible)
            {
                Hide();
            }

            return;
        }

        if (!IsVisible)
        {
            Show();
        }

        IntPtr handle = new WindowInteropHelper(this).Handle;
        Matrix toDevice = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice ?? Matrix.Identity;
        int width = (int)Math.Ceiling(ActualWidth * toDevice.M11);
        int height = (int)Math.Ceiling(ActualHeight * toDevice.M22);
        (int x, int y) = _settings.Corner switch
        {
            OverlayCorner.TopRight => (bounds.Right - width - EdgeOffset, bounds.Top + EdgeOffset),
            OverlayCorner.BottomLeft => (bounds.Left + EdgeOffset, bounds.Bottom - height - EdgeOffset),
            OverlayCorner.BottomRight => (bounds.Right - width - EdgeOffset, bounds.Bottom - height - EdgeOffset),
            _ => (bounds.Left + EdgeOffset, bounds.Top + EdgeOffset)
        };
        SetWindowPos(handle, HwndTopmost, x, y, 0, 0, SwpNoSize | SwpNoActivate);
    }

    private void Unhook()
    {
        if (_foregroundHook != IntPtr.Zero)
        {
            UnhookWinEvent(_foregroundHook);
            _foregroundHook = IntPtr.Zero;
        }

        if (_locationHook != IntPtr.Zero)
        {
            UnhookWinEvent(_locationHook);
            _locationHook = IntPtr.Zero;
        }
    }

    private static IntPtr FindGameWindow(int processId)
    {
        try
        {
            using Process process = Process.GetProcessById(processId);
            return process.MainWindowHandle;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return IntPtr.Zero;
        }
    }

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private delegate void WinEventDelegate(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module, WinEventDelegate callback,
        uint processId, uint threadId, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect rect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);
}
