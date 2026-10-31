using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace PCAnalyzer;

/// <summary>
/// A click-through FPS readout drawn above the game's window. Nothing is injected into the
/// game: this is an ordinary topmost window, so it shows over borderless and windowed games
/// but not over exclusive fullscreen.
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
    private static readonly IntPtr HwndTopmost = new(-1);

    private readonly DispatcherTimer _followTimer;
    private int _processId;
    private IntPtr _gameWindow;

    public OverlayWindow()
    {
        InitializeComponent();
        _followTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(400)
        };
        _followTimer.Tick += (_, _) => FollowGame();
        SourceInitialized += (_, _) => MakeClickThrough();
        Closed += (_, _) => _followTimer.Stop();
    }

    public void Track(int processId)
    {
        if (_processId != processId)
        {
            _processId = processId;
            _gameWindow = IntPtr.Zero;
        }

        if (!_followTimer.IsEnabled)
        {
            _followTimer.Start();
            FollowGame();
        }
    }

    public void SetReading(double? fps)
    {
        if (fps is not { } value || value <= 0)
        {
            FpsText.Text = "—";
            FrametimeText.Text = "waiting";
            StatusDot.Fill = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
            return;
        }

        FpsText.Text = value.ToString("F0");
        FrametimeText.Text = $"{1000 / value:F1} ms";
        StatusDot.Fill = new SolidColorBrush(value switch
        {
            >= 60 => Color.FromRgb(0x55, 0xD6, 0xBE),
            >= 30 => Color.FromRgb(0xF5, 0xC4, 0x51),
            _ => Color.FromRgb(0xF2, 0x6D, 0x6D)
        });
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
            // Some engines render in a window .NET does not report as the main window;
            // the game's own foreground window is the one to follow.
            _gameWindow = foreground;
        }

        bool gameInFront = _gameWindow != IntPtr.Zero && foregroundProcessId == _processId;
        if (!gameInFront || !GetWindowRect(_gameWindow, out NativeRect bounds))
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
        SetWindowPos(handle, HwndTopmost, bounds.Left + EdgeOffset, bounds.Top + EdgeOffset, 0, 0,
            SwpNoSize | SwpNoActivate);
    }

    private static IntPtr FindGameWindow(int processId)
    {
        try
        {
            using Process process = Process.GetProcessById(processId);
            return process.MainWindowHandle;
        }
        catch (ArgumentException)
        {
            return IntPtr.Zero;
        }
        catch (InvalidOperationException)
        {
            return IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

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
}
