using Avalonia.Threading;
using DrishtiRemote.App.Services;

namespace DrishtiRemote.App.ViewModels;

/// <summary>Bindable presentation and commands for the in-app local relay server controls.</summary>
public sealed class LocalRelayViewModel : ObservableObject, IDisposable
{
    private readonly ILocalRelayService _relay;
    private readonly Action<Action> _dispatch;
    private LocalRelayStatus _status;
    private bool _disposed;

    public LocalRelayViewModel(ILocalRelayService relay, Action<Action>? dispatch = null)
    {
        _relay = relay;
        _dispatch = dispatch ?? DefaultDispatch;
        _status = relay.Current;

        StartCommand = new AsyncRelayCommand(
            () => RunAsync(_relay.StartAsync),
            () => CanStart,
            OnCommandError("Could not start the local relay"));
        PauseCommand = new AsyncRelayCommand(
            () => RunAsync(_relay.TogglePauseAsync),
            () => CanPause,
            OnCommandError("Could not pause or resume the local relay"));
        StopCommand = new AsyncRelayCommand(
            () => RunAsync(_relay.StopAsync),
            () => CanStop,
            OnCommandError("Could not stop the local relay"));
        CloseCommand = new AsyncRelayCommand(
            () => RunAsync(_relay.CloseAsync),
            () => CanClose,
            OnCommandError("Could not close the local relay"));
        RefreshCommand = new RelayCommand(Refresh);

        _relay.StatusChanged += OnServiceStatusChanged;
    }

    public AsyncRelayCommand StartCommand { get; }
    public AsyncRelayCommand PauseCommand { get; }
    public AsyncRelayCommand StopCommand { get; }
    public AsyncRelayCommand CloseCommand { get; }
    public RelayCommand RefreshCommand { get; }

    public bool RuntimeAvailable => _status.RuntimeAvailable;

    public string RuntimeText => _status.RuntimeAvailable
        ? $"Runtime ready: {_status.RuntimeDetail}"
        : "Runtime missing: install the .NET 11 runtime (ASP.NET Core Runtime 11, x64).";

    public string StateText => _status.State switch
    {
        LocalRelayState.Stopped => "Stopped",
        LocalRelayState.Starting => "Starting...",
        LocalRelayState.Running => "Running",
        LocalRelayState.Paused => "Paused",
        LocalRelayState.Stopping => "Stopping...",
        LocalRelayState.Faulted => "Error",
        _ => "Unavailable",
    };

    public string ProblemText
    {
        get
        {
            if (!_status.RuntimeAvailable)
            {
                return "Local relay controls are disabled because the .NET 11 runtime (ASP.NET Core Runtime 11, x64) is not installed. Install it, then choose Refresh.";
            }

            if (!_status.ServerAvailable)
            {
                return "The relay server files (relay\\DrishtiRemote.Server.dll) were not found. Install the full Drishti Remote package, then choose Refresh.";
            }

            return _status.UrlProblem;
        }
    }

    public bool HasProblem => !string.IsNullOrEmpty(ProblemText);

    public bool ShowRuntimeMissing => !_status.RuntimeAvailable;

    public bool ShowServerMissing => _status.RuntimeAvailable && !_status.ServerAvailable;

    public bool ShowUrlProblem => _status.RuntimeAvailable && _status.ServerAvailable && !string.IsNullOrEmpty(_status.UrlProblem);

    public string DetailText
    {
        get
        {
            if (HasProblem)
            {
                return string.Empty;
            }

            if (!string.IsNullOrEmpty(_status.Message))
            {
                return _status.Message;
            }

            return _status.State == LocalRelayState.Stopped && _status.Port > 0
                ? $"Stopped. The local relay will listen on port {_status.Port} when started."
                : string.Empty;
        }
    }

    public bool HasDetail => !string.IsNullOrEmpty(DetailText);

    public bool IsStatusError => !HasProblem && _status.IsError;

    public bool IsChipOnline => _status.State == LocalRelayState.Running && !_status.IsError;
    public bool IsChipWarn => _status.State == LocalRelayState.Paused || _status.IsBusy;
    public bool IsChipError => _status.State == LocalRelayState.Faulted || _status.IsError || HasProblem;

    public bool CanStart => _status.CanStart;
    public bool CanPause => _status.CanPause;
    public bool CanStop => _status.CanStop;
    public bool CanClose => _status.CanClose;

    public string PauseButtonText => _status.IsPaused ? "Resume" : "Pause";

    /// <summary>Refreshes runtime/file/URL availability without starting or stopping the relay.</summary>
    public void Refresh()
    {
        _relay.RefreshAvailability();
        UpdateFromService();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _relay.StatusChanged -= OnServiceStatusChanged;
    }

    private async Task RunAsync(Func<Task<bool>> action)
    {
        try
        {
            await action();
        }
        finally
        {
            UpdateFromService();
        }
    }

    private void OnServiceStatusChanged()
    {
        if (_disposed)
        {
            return;
        }

        _dispatch(UpdateFromService);
    }

    private static void DefaultDispatch(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }

    private void UpdateFromService()
    {
        var next = _relay.Current;
        if (Equals(_status, next))
        {
            RaiseCommandStates();
            return;
        }

        _status = next;
        OnPropertyChanged(nameof(RuntimeAvailable));
        OnPropertyChanged(nameof(RuntimeText));
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(ProblemText));
        OnPropertyChanged(nameof(HasProblem));
        OnPropertyChanged(nameof(ShowRuntimeMissing));
        OnPropertyChanged(nameof(ShowServerMissing));
        OnPropertyChanged(nameof(ShowUrlProblem));
        OnPropertyChanged(nameof(DetailText));
        OnPropertyChanged(nameof(HasDetail));
        OnPropertyChanged(nameof(IsStatusError));
        OnPropertyChanged(nameof(IsChipOnline));
        OnPropertyChanged(nameof(IsChipWarn));
        OnPropertyChanged(nameof(IsChipError));
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(CanPause));
        OnPropertyChanged(nameof(CanStop));
        OnPropertyChanged(nameof(CanClose));
        OnPropertyChanged(nameof(PauseButtonText));
        RaiseCommandStates();
    }

    private void RaiseCommandStates()
    {
        StartCommand.RaiseCanExecuteChanged();
        PauseCommand.RaiseCanExecuteChanged();
        StopCommand.RaiseCanExecuteChanged();
        CloseCommand.RaiseCanExecuteChanged();
    }

    private static Action<Exception> OnCommandError(string message) =>
        ex => AppLog.Error("Relay", message, ex);
}
