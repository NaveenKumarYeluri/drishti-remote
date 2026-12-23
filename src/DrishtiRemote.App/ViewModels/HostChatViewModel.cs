using System.Collections.ObjectModel;
using Avalonia.Threading;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Services;

namespace DrishtiRemote.App.ViewModels;

/// <summary>
/// Drives one host-side chat window for an active controller session. The transcript is kept
/// by <see cref="HostService"/> for the lifetime of the session; this view model mirrors it.
/// </summary>
public sealed class HostChatViewModel : ObservableObject, IDisposable
{
    private readonly HostService _host;
    private readonly Guid _sessionId;
    private readonly string _controllerName;
    private bool _isActive;
    private bool _isWindowActive;
    private string _draft = string.Empty;
    private string _statusText = string.Empty;
    private int _disposed;

    public HostChatViewModel(HostService host, ActiveHostSession session)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        ArgumentNullException.ThrowIfNull(session);
        _sessionId = session.Id;
        SessionId = session.Id;
        ControllerName = session.ControllerName;
        _controllerName = session.ControllerName;
        SendCommand = new AsyncRelayCommand(SendAsync, () => CanSend);
        _host.ChatMessageAdded += OnChatMessageAdded;
        _host.StateChanged += OnHostStateChanged;
        _isActive = IsSessionActive();
        ReloadHistory();
        if (_isActive)
        {
            _host.MarkChatRead(_sessionId);
        }
    }

    public Guid SessionId { get; }

    public string ControllerName { get; }

    public string WindowTitle => $"Chat - {ControllerName}";

    public string HeaderSubtitle => IsActive
        ? "End-to-end encrypted session chat. Messages are not saved."
        : "This session has ended.";

    public ObservableCollection<ChatDisplayLine> Lines { get; } = [];

    public bool HasLines => Lines.Count > 0;

    public bool HasNoLines => Lines.Count == 0;

    public AsyncRelayCommand SendCommand { get; }

    public bool IsActive
    {
        get => _isActive;
        private set
        {
            if (SetProperty(ref _isActive, value))
            {
                OnPropertyChanged(nameof(HeaderSubtitle));
                OnPropertyChanged(nameof(CanSend));
                SendCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string Draft
    {
        get => _draft;
        set
        {
            if (SetProperty(ref _draft, value))
            {
                if (!string.IsNullOrEmpty(StatusText))
                {
                    StatusText = string.Empty;
                }

                OnPropertyChanged(nameof(CanSend));
                SendCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool CanSend => IsActive && !string.IsNullOrWhiteSpace(_draft);

    public string StatusText
    {
        get => _statusText;
        private set
        {
            if (SetProperty(ref _statusText, value))
            {
                OnPropertyChanged(nameof(HasStatusText));
            }
        }
    }

    public bool HasStatusText => !string.IsNullOrEmpty(_statusText);

    /// <summary>Called by the chat window when it gains or loses activation.</summary>
    public void SetWindowActive(bool active)
    {
        _isWindowActive = active;
        if (active && IsActive)
        {
            _host.MarkChatRead(_sessionId);
        }
    }

    private bool IsSessionActive() => _host.Status.Sessions.Any(s => s.Id == _sessionId);

    private async Task SendAsync()
    {
        if (!IsActive)
        {
            StatusText = "This session has ended.";
            return;
        }

        var result = await _host.SendChatAsync(_sessionId, Draft);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (result.Success)
        {
            Draft = string.Empty;
            StatusText = string.Empty;
        }
        else
        {
            StatusText = result.ErrorMessage ?? "Message not sent.";
            if (!IsSessionActive())
            {
                IsActive = false;
            }
        }
    }

    private void OnChatMessageAdded(Guid sessionId, HostChatMessage message)
    {
        if (sessionId != _sessionId || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        RunOnUi(() =>
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            ReloadHistory();
            if (message.FromController && _isWindowActive && IsActive)
            {
                _host.MarkChatRead(_sessionId);
            }
        });
    }

    private void OnHostStateChanged()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        RunOnUi(() =>
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            var active = IsSessionActive();
            if (active)
            {
                ReloadHistory();
            }

            IsActive = active;
        });
    }

    private void ReloadHistory()
    {
        var desired = _host.GetChatHistory(_sessionId)
            .Select(m => new ChatDisplayLine
            {
                Author = m.FromController ? _controllerName : "You",
                Text = m.Text,
                TimeText = m.TimestampUtc.ToLocalTime().ToString("HH:mm"),
                IsOutgoing = !m.FromController,
            })
            .ToList();

        var prefixMatches = desired.Count >= Lines.Count;
        if (prefixMatches)
        {
            for (var i = 0; i < Lines.Count; i++)
            {
                var current = Lines[i];
                var next = desired[i];
                if (current.Author != next.Author ||
                    current.Text != next.Text ||
                    current.TimeText != next.TimeText ||
                    current.IsOutgoing != next.IsOutgoing)
                {
                    prefixMatches = false;
                    break;
                }
            }
        }

        if (prefixMatches)
        {
            for (var i = Lines.Count; i < desired.Count; i++)
            {
                Lines.Add(desired[i]);
            }
        }
        else
        {
            Lines.Clear();
            foreach (var line in desired)
            {
                Lines.Add(line);
            }
        }

        OnPropertyChanged(nameof(HasLines));
        OnPropertyChanged(nameof(HasNoLines));
    }

    private static void RunOnUi(Action action)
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

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _host.ChatMessageAdded -= OnChatMessageAdded;
        _host.StateChanged -= OnHostStateChanged;
    }
}
