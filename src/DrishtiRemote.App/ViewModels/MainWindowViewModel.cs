using Avalonia;
using Avalonia.Styling;
using Avalonia.Threading;
using DrishtiRemote.App.Services;
using DrishtiRemote.Core.Net;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Services;
using DrishtiRemote.Core.Storage;
using DrishtiRemote.Core.Transport;

namespace DrishtiRemote.App.ViewModels;

public sealed class MainWindowViewModel : ObservableObject, IDisposable
{
    private static readonly string[] PageNames = ["Home", "Connect", "Sessions", "Settings", "About"];

    private readonly SettingsStore _store;
    private readonly AppSettings _settings;
    private readonly HostService _host;
    private readonly LocalRelayService _localRelay;
    private readonly string _version;

    private HostOptions? _activeHostOptions;
    private string _selectedPage = "Home";
    private object _currentPage;
    private bool _hasActiveSession;
    private string _activeSessionText = string.Empty;
    private bool _hasUnreadChat;
    private string _unreadChatText = string.Empty;
    private ControllerConnectRequest? _lastOutgoingRequest;
    private bool _reconnecting;
    private bool _disposed;

    public MainWindowViewModel(
        SettingsStore store,
        AppSettings settings,
        HostService host,
        string version,
        IUpdateService? updateService = null,
        Action? requestAppExit = null)
    {
        _store = store;
        _settings = settings;
        _host = host;
        _version = version;
        var updates = updateService ?? new UnavailableUpdateService(version);

        NavigateCommand = new RelayCommand(p =>
        {
            if (p is string page)
            {
                SelectedPage = page;
            }
        });

        EndSessionsCommand = new RelayCommand(() => _host.DisconnectAllSessions(), () => HasActiveSession);
        OpenUnreadChatCommand = new RelayCommand(OpenUnreadChat, () => HasUnreadChat);

        Connect = new ConnectViewModel(
            () => _settings,
            SaveSettingsQuietly,
            OnControllerConnected);

        Home = new HomeViewModel(
            host,
            goToConnect: () => SelectedPage = "Connect",
            connectToLanDevice: device =>
            {
                SelectedPage = "Connect";
                Connect.PrefillDirect(device.EndPointText);
            },
            setAllowIncoming: SetAllowIncoming,
            openChat: OpenHostChat);

        Sessions = new SessionsViewModel(ClearHistory);
        _localRelay = new LocalRelayService(() => _settings.RelayUrl);
        Settings = new SettingsViewModel(
            () => _settings,
            ApplySettingsAsync,
            SaveSettingsQuietly,
            _localRelay,
            updates,
            requestAppExit);
        About = new AboutViewModel(version);

        _currentPage = Home;

        host.StateChanged += OnHostStateChanged;
        host.ConsentRequested += OnHostConsentRequested;
        host.HistoryRecorded += OnHostHistoryRecorded;
        host.ChatMessageAdded += OnHostChatMessageAdded;

        Sessions.Refresh(_settings.History);
    }

    /// <summary>Raised on the UI thread when an attended connection needs host approval.</summary>
    public event Action<ConsentPrompt>? ConsentRequested;

    /// <summary>Raised on the UI thread when a controller session was established and a viewer should open.</summary>
    public event Action<ViewerViewModel>? ViewerRequested;

    /// <summary>Raised on the UI thread when the host should open a chat window for a session.</summary>
    public event Action<HostChatViewModel>? HostChatRequested;

    public HomeViewModel Home { get; }
    public ConnectViewModel Connect { get; }
    public SessionsViewModel Sessions { get; }
    public SettingsViewModel Settings { get; }
    public AboutViewModel About { get; }

    public RelayCommand NavigateCommand { get; }
    public RelayCommand EndSessionsCommand { get; }
    public RelayCommand OpenUnreadChatCommand { get; }

    public string SelectedPage
    {
        get => _selectedPage;
        set
        {
            if (string.IsNullOrEmpty(value) || !PageNames.Contains(value))
            {
                return;
            }

            if (!SetProperty(ref _selectedPage, value))
            {
                return;
            }

            CurrentPage = value switch
            {
                "Connect" => Connect,
                "Sessions" => Sessions,
                "Settings" => Settings,
                "About" => About,
                _ => Home,
            };

            if (value == "Sessions")
            {
                Sessions.Refresh(_settings.History);
            }
            else if (value == "Settings")
            {
                Settings.LoadFromSettings();
            }
            else if (value == "Home")
            {
                RefreshHostUi();
            }

            OnPropertyChanged(nameof(IsHomeSelected));
            OnPropertyChanged(nameof(IsConnectSelected));
            OnPropertyChanged(nameof(IsSessionsSelected));
            OnPropertyChanged(nameof(IsSettingsSelected));
            OnPropertyChanged(nameof(IsAboutSelected));
        }
    }

    public object CurrentPage
    {
        get => _currentPage;
        private set => SetProperty(ref _currentPage, value);
    }

    public bool IsHomeSelected => SelectedPage == "Home";
    public bool IsConnectSelected => SelectedPage == "Connect";
    public bool IsSessionsSelected => SelectedPage == "Sessions";
    public bool IsSettingsSelected => SelectedPage == "Settings";
    public bool IsAboutSelected => SelectedPage == "About";

    public bool HasActiveSession
    {
        get => _hasActiveSession;
        private set
        {
            if (SetProperty(ref _hasActiveSession, value))
            {
                EndSessionsCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string ActiveSessionText
    {
        get => _activeSessionText;
        private set => SetProperty(ref _activeSessionText, value);
    }

    public bool HasUnreadChat
    {
        get => _hasUnreadChat;
        private set
        {
            if (SetProperty(ref _hasUnreadChat, value))
            {
                OpenUnreadChatCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string UnreadChatText
    {
        get => _unreadChatText;
        private set => SetProperty(ref _unreadChatText, value);
    }

    /// <summary>Applies theme, starts hosting, and loads initial state. Call once from the UI thread.</summary>
    public async Task StartAsync()
    {
        try
        {
            SaveSettingsQuietly();
            ApplyTheme();
            RefreshHostUi();
            var options = BuildHostOptions();
            await _host.StartAsync(options);
            _activeHostOptions = options;
            RefreshHostUi();
            AppLog.Info(
                "Host",
                $"Hosting started (relay={(options.EnableRelay ? "on" : "off")}, direct={(options.EnableDirectListener ? $"on port {options.DirectPort}" : "off")}, lan={(options.EnableLanDiscovery ? "on" : "off")}, accept={(options.AllowIncoming ? "on" : "off")}).");
        }
        catch (Exception ex)
        {
            Home.Refresh(_host.Status, _settings.AllowIncoming, _settings.UnattendedEnabled);
            AppLog.Error("Host", "Host start failed", ex);
            System.Diagnostics.Debug.WriteLine($"Host start failed: {ex}");
        }

        // Automatic update checks are opt-in; when enabled, catch up on startup if due.
        Settings.Update.StartAutomaticChecks();
    }

    /// <summary>Saves the current settings, applies the theme, and restarts hosting only if hosting options changed.</summary>
    public async Task ApplySettingsAsync()
    {
        _store.Save(_settings);
        ApplyTheme();
        Connect.SyncFromSettings();
        Settings.LoadFromSettings();

        var options = BuildHostOptions();
        if (!_host.IsRunning || !HostOptionsEqual(_activeHostOptions, options))
        {
            await _host.StartAsync(options);
            _activeHostOptions = options;
            AppLog.Info("Host", "Hosting restarted with updated settings.");
        }

        RefreshHostUi();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _host.StateChanged -= OnHostStateChanged;
        _host.ConsentRequested -= OnHostConsentRequested;
        _host.HistoryRecorded -= OnHostHistoryRecorded;
        _host.ChatMessageAdded -= OnHostChatMessageAdded;
        Settings.Dispose();
        _localRelay.Dispose();
        try
        {
            _host.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(4));
        }
        catch
        {
            // Process is exiting.
        }
    }

    private HostOptions BuildHostOptions() => HostOptions.FromSettings(_settings) with { Version = _version };

    private void ApplyTheme()
    {
        var app = Application.Current;
        if (app is null)
        {
            return;
        }

        app.RequestedThemeVariant = _settings.Theme switch
        {
            "Light" => ThemeVariant.Light,
            "Dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default,
        };
    }

    private void SetAllowIncoming(bool allow)
    {
        var previous = _settings.AllowIncoming;
        _settings.AllowIncoming = allow;
        _ = ApplyAllowIncomingAsync(previous);
    }

    private async Task ApplyAllowIncomingAsync(bool previous)
    {
        try
        {
            await ApplySettingsAsync();
            Settings.LoadFromSettings();
        }
        catch (Exception ex)
        {
            _settings.AllowIncoming = previous;
            Settings.LoadFromSettings();
            RefreshHostUi();
            AppLog.Error("Host", "Could not update incoming connection setting", ex);
            System.Diagnostics.Debug.WriteLine($"Could not update AllowIncoming: {ex}");
        }
    }

    private void OnControllerConnected(ControllerService controller, ControllerSessionInfo info, ControllerConnectRequest request)
    {
        AppLog.Info(
            "Connect",
            $"Outgoing session established with {info.HostName} via {(info.TransportKind == TransportKind.DirectUdp ? "direct P2P" : info.Mode == ConnectionMode.Direct ? "direct" : "relay")} using {(info.AuthMode == ControlTypes.AuthPassword ? "unattended password" : "one-time code")}.");
        _lastOutgoingRequest = request;
        var viewer = new ViewerViewModel(controller, info, _settings, RecordHistory, ReconnectLastAsync);
        var handler = ViewerRequested;
        if (handler is null)
        {
            _ = viewer.DisposeAsync();
            return;
        }

        handler(viewer);
    }

    /// <summary>
    /// Reconnects to the most recent outgoing host using the in-memory request (no stored
    /// secret). Returns null on success (a new viewer is opened), or an error message.
    /// </summary>
    private async Task<string?> ReconnectLastAsync()
    {
        var request = _lastOutgoingRequest;
        if (request is null)
        {
            return "There is no recent session to reconnect.";
        }

        if (_reconnecting)
        {
            return "A reconnect attempt is already in progress.";
        }

        _reconnecting = true;
        var controller = new ControllerService();
        try
        {
            AppLog.Info(
                "Connect",
                $"Reconnecting to {infoHostLabel(request)} via {(request.Mode == ConnectionMode.Direct ? "direct" : "relay")}.");
            var result = await controller.ConnectAsync(request);
            if (!result.Success || result.Info is null)
            {
                await controller.DisposeAsync();
                return result.ErrorMessage ?? "The connection could not be established.";
            }

            OnControllerConnected(controller, result.Info, request);
            return null;
        }
        catch (Exception ex)
        {
            try
            {
                await controller.DisposeAsync();
            }
            catch
            {
                // ignored
            }

            AppLog.Error("Connect", "Reconnect failed", ex);
            return ex.Message;
        }
        finally
        {
            _reconnecting = false;
        }
    }

    private static string infoHostLabel(ControllerConnectRequest request) =>
        request.Mode == ConnectionMode.Relay ? $"device {request.Target}" : request.Target;

    private void RecordHistory(SessionHistoryEntry entry)
    {
        AppLog.Info(
            "Session",
            $"{(entry.Direction == "outgoing" ? "Outgoing" : "Incoming")} session with {entry.PeerName} ended: {entry.Outcome} ({entry.Mode}, {entry.AuthMode}, {entry.DurationSeconds}s).");
        Dispatcher.UIThread.Post(() =>
        {
            _settings.AddHistory(entry);
            SaveSettingsQuietly();
            Sessions.Refresh(_settings.History);
        });
    }

    private void ClearHistory()
    {
        _settings.History.Clear();
        SaveSettingsQuietly();
        Sessions.Refresh(_settings.History);
    }

    private void SaveSettingsQuietly()
    {
        try
        {
            _store.Save(_settings);
        }
        catch (Exception ex)
        {
            AppLog.Error("Settings", "Could not save settings", ex);
            System.Diagnostics.Debug.WriteLine($"Could not save settings: {ex.Message}");
        }
    }

    private void OnHostStateChanged()
    {
        if (_disposed)
        {
            return;
        }

        Dispatcher.UIThread.Post(RefreshHostUi);
    }

    private void OnHostConsentRequested(ConsentPrompt prompt)
    {
        AppLog.Info(
            "Consent",
            $"Connection request from {prompt.ControllerName} via {(prompt.TransportKind switch { TransportKind.Relay => "relay", TransportKind.DirectUdp => "direct P2P", _ => "direct" })} using {(prompt.AuthMode == ControlTypes.AuthPassword ? "unattended password" : "one-time code")}{(prompt.ViewOnly ? " (view only)" : string.Empty)}.");
        _ = prompt.Decision.ContinueWith(
            task => AppLog.Info(
                "Consent",
                task.Result
                    ? $"Approved connection request from {prompt.ControllerName}."
                    : $"Declined or timed out connection request from {prompt.ControllerName}."),
            TaskScheduler.Default);

        Dispatcher.UIThread.Post(() =>
        {
            var handler = ConsentRequested;
            if (handler is null || _disposed)
            {
                prompt.Deny();
                return;
            }

            handler(prompt);
        });
    }

    private void OnHostHistoryRecorded(SessionHistoryEntry entry) => RecordHistory(entry);

    private void OnHostChatMessageAdded(Guid sessionId, HostChatMessage message)
    {
        if (!message.FromController || _disposed)
        {
            return;
        }

        var session = _host.Status.Sessions.FirstOrDefault(s => s.Id == sessionId);
        var name = session?.ControllerName ?? "a remote session";
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            Home.ShowNotice($"New chat message from {name}.");
        });
    }

    private void OpenHostChat(ActiveHostSession session)
    {
        Home.ClearNotice();
        var handler = HostChatRequested;
        if (handler is null)
        {
            return;
        }

        handler(new HostChatViewModel(_host, session));
    }

    private void OpenUnreadChat()
    {
        var unread = _host.Status.Sessions.Where(s => s.UnreadChatCount > 0).ToArray();
        if (unread.Length == 1)
        {
            OpenHostChat(unread[0]);
            return;
        }

        if (unread.Length > 1)
        {
            SelectedPage = "Home";
        }
    }

    private void RefreshHostUi()
    {
        if (_disposed)
        {
            return;
        }

        var status = _host.Status;
        var unattended = _settings.UnattendedEnabled && _settings.GetUnattendedVerifier() is not null;
        Home.Refresh(status, _settings.AllowIncoming, unattended);

        var sessions = status.Sessions;
        HasActiveSession = sessions.Count > 0;
        if (sessions.Count == 1)
        {
            var s = sessions[0];
            ActiveSessionText = $"{s.ControllerName} is controlling this PC via {s.TransportLabel.ToLowerInvariant()} ({AuthLabel(s.AuthMode)}).";
        }
        else if (sessions.Count > 1)
        {
            ActiveSessionText = $"{sessions.Count} remote sessions are active on this PC: {string.Join(", ", sessions.Select(s => s.ControllerName))}.";
        }
        else
        {
            ActiveSessionText = string.Empty;
        }

        var unread = sessions.Where(s => s.UnreadChatCount > 0).ToArray();
        HasUnreadChat = unread.Length > 0;
        UnreadChatText = unread.Length switch
        {
            0 => string.Empty,
            1 => unread[0].UnreadChatCount == 1
                ? $"{unread[0].ControllerName} sent a new chat message."
                : $"{unread[0].ControllerName} sent {unread[0].UnreadChatCount} chat messages.",
            _ => $"{unread.Length} sessions have unread chat messages: {string.Join(", ", unread.Select(s => $"{s.ControllerName} ({s.UnreadChatCount})"))}.",
        };
    }

    private static string AuthLabel(string authMode) => authMode == "password" ? "unattended password" : "one-time code";

    private static bool HostOptionsEqual(HostOptions? left, HostOptions? right)
    {
        if (left is null || right is null)
        {
            return false;
        }

        return left.DeviceId == right.DeviceId &&
               left.DisplayName == right.DisplayName &&
               left.RelayUrl == right.RelayUrl &&
               left.AllowIncoming == right.AllowIncoming &&
               left.AllowAttended == right.AllowAttended &&
               left.EnableRelay == right.EnableRelay &&
               left.EnableDirectListener == right.EnableDirectListener &&
               left.EnableLanDiscovery == right.EnableLanDiscovery &&
               left.EnableP2P == right.EnableP2P &&
               left.ShareAudio == right.ShareAudio &&
               left.DirectPort == right.DirectPort &&
               left.DefaultJpegQuality == right.DefaultJpegQuality &&
               left.DefaultMaxFps == right.DefaultMaxFps &&
               Math.Abs(left.DefaultScale - right.DefaultScale) < 0.0001 &&
               left.Version == right.Version &&
               VerifiersEqual(left.UnattendedVerifier, right.UnattendedVerifier);
    }

    private static bool VerifiersEqual(Core.Security.SrpVerifier? left, Core.Security.SrpVerifier? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        return left.Salt.AsSpan().SequenceEqual(right.Salt) && left.Verifier.AsSpan().SequenceEqual(right.Verifier);
    }
}
