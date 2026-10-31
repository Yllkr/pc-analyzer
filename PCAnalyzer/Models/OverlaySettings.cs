using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace PCAnalyzer.Models;

public enum OverlayCorner
{
    TopLeft,
    TopRight,
    BottomLeft,
    BottomRight
}

public enum OverlayHotkey
{
    None,
    CtrlShiftO,
    CtrlShiftF10,
    AltF12
}

/// <summary>What the in-game overlay shows and how it looks. Saved with the user settings.</summary>
public sealed class OverlaySettings : INotifyPropertyChanged
{
    private bool _showFps = true;
    private bool _showOnePercentLow = true;
    private bool _showFrametime = true;
    private bool _showCpuUsage = true;
    private bool _showGpuUsage = true;
    private bool _showCpuTemp = true;
    private bool _showGpuTemp = true;
    private bool _showRam = true;
    private bool _showVram = true;
    private bool _showGraph = true;
    private OverlayCorner _corner = OverlayCorner.TopLeft;
    private double _scale = 1.0;
    private double _opacity = 0.85;
    private string _textColor = "#F2F5FA";
    private OverlayHotkey _hotkey = OverlayHotkey.CtrlShiftO;

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool ShowFps { get => _showFps; set => Set(ref _showFps, value); }
    public bool ShowOnePercentLow { get => _showOnePercentLow; set => Set(ref _showOnePercentLow, value); }
    public bool ShowFrametime { get => _showFrametime; set => Set(ref _showFrametime, value); }
    public bool ShowCpuUsage { get => _showCpuUsage; set => Set(ref _showCpuUsage, value); }
    public bool ShowGpuUsage { get => _showGpuUsage; set => Set(ref _showGpuUsage, value); }
    public bool ShowCpuTemp { get => _showCpuTemp; set => Set(ref _showCpuTemp, value); }
    public bool ShowGpuTemp { get => _showGpuTemp; set => Set(ref _showGpuTemp, value); }
    public bool ShowRam { get => _showRam; set => Set(ref _showRam, value); }
    public bool ShowVram { get => _showVram; set => Set(ref _showVram, value); }
    public bool ShowGraph { get => _showGraph; set => Set(ref _showGraph, value); }
    public OverlayCorner Corner { get => _corner; set => Set(ref _corner, value); }
    public double Scale { get => _scale; set => Set(ref _scale, Math.Clamp(value, 0.6, 2.0)); }
    public double Opacity { get => _opacity; set => Set(ref _opacity, Math.Clamp(value, 0.3, 1.0)); }
    public string TextColor { get => _textColor; set => Set(ref _textColor, string.IsNullOrWhiteSpace(value) ? "#F2F5FA" : value); }
    public OverlayHotkey Hotkey { get => _hotkey; set => Set(ref _hotkey, value); }

    [JsonIgnore]
    public IReadOnlyList<OverlayCorner> Corners => Enum.GetValues<OverlayCorner>();

    [JsonIgnore]
    public IReadOnlyList<OverlayHotkey> Hotkeys => Enum.GetValues<OverlayHotkey>();

    [JsonIgnore]
    public IReadOnlyList<string> TextColors => ["#F2F5FA", "#55D6BE", "#F5C451", "#7AA7FF", "#FF8FB1"];

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

public enum StatLevel
{
    Neutral,
    Good,
    Warning,
    Bad
}

/// <summary>Green / yellow / red thresholds for overlay values. Unknown values stay neutral.</summary>
public static class StatThresholds
{
    public static StatLevel Fps(double? fps) => fps switch
    {
        null => StatLevel.Neutral,
        >= 60 => StatLevel.Good,
        >= 30 => StatLevel.Warning,
        _ => StatLevel.Bad
    };

    public static StatLevel Frametime(double? milliseconds) => milliseconds switch
    {
        null => StatLevel.Neutral,
        <= 16.7 => StatLevel.Good,
        <= 33.4 => StatLevel.Warning,
        _ => StatLevel.Bad
    };

    /// <summary>A CPU near 100% usually limits frame rate; a GPU near 100% is normal, so it is not colored.</summary>
    public static StatLevel CpuUsage(double? percent) => percent switch
    {
        null => StatLevel.Neutral,
        >= 95 => StatLevel.Bad,
        >= 85 => StatLevel.Warning,
        _ => StatLevel.Good
    };

    public static StatLevel CpuTemp(double? celsius) => celsius switch
    {
        null => StatLevel.Neutral,
        >= 90 => StatLevel.Bad,
        >= 80 => StatLevel.Warning,
        _ => StatLevel.Good
    };

    public static StatLevel GpuTemp(double? celsius) => celsius switch
    {
        null => StatLevel.Neutral,
        > 85 => StatLevel.Bad,
        >= 75 => StatLevel.Warning,
        _ => StatLevel.Good
    };

    public static StatLevel RamUsage(double? percent) => percent switch
    {
        null => StatLevel.Neutral,
        >= 90 => StatLevel.Bad,
        >= 80 => StatLevel.Warning,
        _ => StatLevel.Good
    };
}
