using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using PCAnalyzer.Optimization;
using PCAnalyzer.Optimization.Tweaks;

namespace PCAnalyzer.ViewModels;

/// <summary>One card in the Tweaks tab: what the tweak does, its detected state, and Apply / Undo.</summary>
public sealed class TweakCardViewModel : INotifyPropertyChanged
{
    private readonly AsyncCommand _applyCommand;
    private readonly AsyncCommand _undoCommand;
    private readonly Func<bool> _isBusy;
    private TweakState _state = new(true, false, "Detecting…");
    private bool _hasSavedState;
    private string _lastResult = string.Empty;

    public TweakCardViewModel(
        ITweak tweak,
        Func<TweakCardViewModel, Task> apply,
        Func<TweakCardViewModel, Task> undo,
        Func<bool> isBusy)
    {
        Tweak = tweak;
        _isBusy = isBusy;
        _applyCommand = new AsyncCommand(() => apply(this), () => !_isBusy() && _state.Supported && !_state.IsApplied);
        _undoCommand = new AsyncCommand(() => undo(this), () => !_isBusy() && _hasSavedState);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ITweak Tweak { get; }

    public string Name => Tweak.Name;

    public string Description => Tweak.Description;

    public string ExpectedBenefit => Tweak.ExpectedBenefit;

    public string TradeOff => Tweak.TradeOff;

    public bool HasTradeOff => !string.IsNullOrEmpty(Tweak.TradeOff);

    public bool IsAdvanced => Tweak.RiskLevel >= OptimizationRiskLevel.Advanced;

    public string RiskBadge => IsAdvanced ? "Advanced" : "Safe";

    public string Requirements => string.Join(" · ", new[]
    {
        Tweak.RequiresAdministrator ? "Needs administrator" : null,
        Tweak.RequiresRestart ? "Restart required" : null
    }.OfType<string>());

    public ICommand ApplyCommand => _applyCommand;

    public ICommand UndoCommand => _undoCommand;

    public TweakState State
    {
        get => _state;
        set
        {
            if (SetField(ref _state, value))
            {
                OnPropertyChanged(nameof(StateDisplay));
                OnPropertyChanged(nameof(IsApplied));
                OnPropertyChanged(nameof(IsSupported));
                RefreshCommands();
            }
        }
    }

    public string StateDisplay => State.Display;

    public bool IsApplied => State.IsApplied;

    public bool IsSupported => State.Supported;

    /// <summary>True while PC Analyzer holds the original values, so Undo is possible.</summary>
    public bool HasSavedState
    {
        get => _hasSavedState;
        set
        {
            if (SetField(ref _hasSavedState, value))
            {
                RefreshCommands();
            }
        }
    }

    public string LastResult
    {
        get => _lastResult;
        set => SetField(ref _lastResult, value);
    }

    public void RefreshCommands()
    {
        _applyCommand.NotifyCanExecuteChanged();
        _undoCommand.NotifyCanExecuteChanged();
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
