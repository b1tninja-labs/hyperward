using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace HyperWard.Gui.ViewModels;

/// <summary>The usual change notification, so the library needs no MVVM package.</summary>
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        Raise(name);
        return true;
    }
}

/// <summary>
/// A button: its label, whether it can be used and, when it cannot, why. The reason is shown as the control's accessible help text
/// (docs/gui-design.md section 6). This is presentation only; the broker's check is the control.
/// </summary>
public sealed class UiAction : ObservableObject, ICommand
{
    private readonly Func<string?> _whyNot;
    private readonly Func<Task> _run;
    private string _reason = "";
    private bool _isEnabled;

    public UiAction(string id, string label, Func<string?> whyNot, Func<Task> run)
    {
        Id = id;
        Label = label;
        _whyNot = whyNot;
        _run = run;
        Refresh();
    }

    public event EventHandler? CanExecuteChanged;

    /// <summary>A stable name for UI Automation.</summary>
    public string Id { get; }

    public string Label { get; }

    /// <summary>Why the action is unavailable, or empty when it is available.</summary>
    public string Reason
    {
        get => _reason;
        private set => Set(ref _reason, value);
    }

    public bool IsEnabled
    {
        get => _isEnabled;
        private set => Set(ref _isEnabled, value);
    }

    /// <summary>Asks again whether the action is available.</summary>
    public void Refresh()
    {
        var why = _whyNot();
        Reason = why ?? "";
        IsEnabled = why is null;
        CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Runs the action if it is available now.</summary>
    public Task RunAsync() => _whyNot() is null ? _run() : Task.CompletedTask;

    bool ICommand.CanExecute(object? parameter) => IsEnabled;

    // An exception the action did not turn into an activity row is a bug: async void hands it to the UI's unhandled-exception handler.
    async void ICommand.Execute(object? parameter) => await RunAsync();
}
