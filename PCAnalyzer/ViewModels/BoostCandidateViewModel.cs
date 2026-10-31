using System.ComponentModel;
using PCAnalyzer.Boost;

namespace PCAnalyzer.ViewModels;

/// <summary>One line of the Game Boost checklist. The user decides what gets paused.</summary>
public sealed class BoostCandidateViewModel(BoostCandidate candidate, bool isSelected, bool canChange) : INotifyPropertyChanged
{
    private bool _isSelected = isSelected && canChange;

    public event PropertyChangedEventHandler? PropertyChanged;

    public BoostCandidate Candidate { get; private set; } = candidate;

    public string DisplayName => Candidate.DisplayName;

    public string Reason => Candidate.Reason;

    public string KindDisplay => Candidate.Kind == BoostItemKind.App
        ? Candidate.ProcessIds.Count == 1 ? "App" : $"App · {Candidate.ProcessIds.Count} processes"
        : "Service";

    /// <summary>Services can only be paused when PC Analyzer runs as administrator.</summary>
    public bool CanChange { get; } = canChange;

    public string Requirement => CanChange ? string.Empty : "Needs administrator";

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value && CanChange)
            {
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }
    }

    /// <summary>Keeps the user's tick while the process list refreshes.</summary>
    public void Update(BoostCandidate refreshed)
    {
        Candidate = refreshed;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(KindDisplay)));
    }
}
