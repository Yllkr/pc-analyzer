using System.Windows.Input;

namespace PCAnalyzer.ViewModels;

public sealed class AsyncCommand(
    Func<Task> execute,
    Func<bool>? canExecute = null,
    bool allowConcurrentExecutions = false) : ICommand
{
    private bool _isExecuting;

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) =>
        (allowConcurrentExecutions || !_isExecuting)
        && (canExecute?.Invoke() ?? true);

    public async void Execute(object? parameter)
    {
        if (!CanExecute(parameter))
        {
            return;
        }

        if (!allowConcurrentExecutions)
        {
            _isExecuting = true;
            NotifyCanExecuteChanged();
        }

        try
        {
            await execute();
        }
        finally
        {
            if (!allowConcurrentExecutions)
            {
                _isExecuting = false;
                NotifyCanExecuteChanged();
            }
        }
    }

    public void NotifyCanExecuteChanged() =>
        CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
