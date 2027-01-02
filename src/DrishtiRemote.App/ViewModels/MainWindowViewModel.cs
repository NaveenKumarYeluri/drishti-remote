using Avalonia;
using Avalonia.Styling;
using Avalonia.Threading;
using DrishtiRemote.App.Services;
using DrishtiRemote.Core.Net;
using DrishtiRemote.Core.Platform;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Security;
using DrishtiRemote.Core.Services;
using DrishtiRemote.Core.Session;
using DrishtiRemote.Core.Storage;
using DrishtiRemote.Core.Transport;

namespace DrishtiRemote.App.ViewModels;

public sealed class MainWindowViewModel : ObservableObject, IDisposable
{
    private static readonly string[] PageNames =
        ["Home", "Connect", "Sessions", "Settings", "Recordings", "Updates", "Logs", "Unattended", "Appearance", "About"];

    private readonly SettingsStore _store;
    private readonly AppSettings _settings;
    private readonly HostService _host;
    private readonly LocalRelayService _localRelay;
    private readonly SemaphoreSlim _applySettingsGate = new(1, 1);
    private readonly string _version;
    private readonly IHostPresence _hostPresence;
    private readonly IElevationService _elevationService;

    private HostOptions? _activeHostOptions;
    private IDisposable? _hostLease;
    private bool _externalHostActive;
    private string _selectedPage = "Home";
    private object _currentPage;
    private bool _hasActiveSession;
    private string _activeSessionText = string.Empty;
    private bool _hasUnreadChat;
    private string _unreadChatText = string.Empty;
    private ControllerConnectRequest? _lastOutgoingRequest;
    private bool _reconnecting;
    private bool _disposed;
    private Guid? _chatNoticeSessionId;
    private string _chatNoticeText = string.Empty;

    public MainWindowViewModel(
        SettingsStore store,
        AppSettings settings,
        HostService host,
        string version,
        IUpdateService? updateService = null,
        Action? requestAppExit = null,
        IHostPresence? hostPresence = null,
        IElevationService? elevationService = null)
    {
        _store = store;
        _settings = settings;
        _host = host;
        _version = version;
        _hostPresence = hostPresence ?? NoopHostPresence.Instance;
        _elevationService = elevationService ?? UnavailableElevationService.Instance;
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
            requestAppExit,
            elevationService: _elevationService);
        RecordingsPage = new RecordingsPageViewModel(Settings);
        UpdatesPage = new UpdatesPageViewModel(Settings);
        LogsPage = new LogsPageViewModel(Settings);
        UnattendedPage = new UnattendedPageViewModel(Settings);
        AppearancePage = new AppearancePageViewModel(Settings);
        About = new AboutViewModel(version);

        _currentPage = Home;

        host.StateChanged += OnHostStateChanged;
        host.ConsentRequested += OnHostConsentRequested;
        host.FileOfferRequested += OnHostFileOfferRequested;
        host.HistoryRecorded += OnHostHistoryRecorded;
        host.ChatMessageAdded += OnHostChatMessageAdded;

        Sessions.Refresh(_settings.History);
    }

    /// <summary>Raised on the UI thread when an attended connection needs host approval.</summary>
    public event Action<ConsentPrompt>? ConsentRequested;

    /// <summary>Raised on the UI thread when a controller offers a regular file and the host asks first.</summary>
    public event Action<HostFileOfferPrompt>? HostFileOfferRequested;

    /// <summary>Raised on the UI thread when a controller session was established and a viewer should open.</summary>
    public event Action<ViewerViewModel>? ViewerRequested;

    /// <summary>Raised on the UI thread when the host should open a chat window for a session.</summary>
    public event Action<HostChatViewModel>? HostChatRequested;

    public HomeViewModel Home { get; }
    public ConnectViewModel Connect { get; }
    public SessionsViewModel Sessions { get; }
    public SettingsViewModel Settings { get; }
    public RecordingsPageViewModel RecordingsPage { get; }
    public UpdatesPageViewModel UpdatesPage { get; }
    public LogsPageViewModel LogsPage { get; }
    public UnattendedPageViewModel UnattendedPage { get; }
    public AppearancePageViewModel AppearancePage { get; }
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
                "Recordings" => RecordingsPage,
                "Updates" => UpdatesPage,
                "Logs" => LogsPage,
                "Unattended" => UnattendedPage,
                "Appearance" => AppearancePage,
                "About" => About,
                _ => Home,
            };

            if (value == "Sessions")
            {
                Sessions.Refresh(_settings.History);
            }
            else if (value is "Settings" or "Recordings" or "Updates" or "Logs" or "Unattended" or "Appearance")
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
            OnPropertyChanged(nameof(IsRecordingsSelected));
            OnPropertyChanged(nameof(IsUpdatesSelected));
            OnPropertyChanged(nameof(IsLogsSelected));
            OnPropertyChanged(nameof(IsUnattendedSelected));
            OnPropertyChanged(nameof(IsAppearanceSelected));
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
    public bool IsRecordingsSelected => SelectedPage == "Recordings";
    public bool IsUpdatesSelected => SelectedPage == "Updates";
    public bool IsLogsSelected => SelectedPage == "Logs";
    public bool IsUnattendedSelected => SelectedPage == "Unattended";
    public bool IsAppearanceSelected => SelectedPage == "Appearance";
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
        await _applySettingsGate.WaitAsync();
        try
        {
            try
            {
                SaveSettingsQuietly();
                ApplyTheme();
                RefreshHostUi();
            }
            catch (Exception ex)
            {
                AppLog.Error("App", "Startup state refresh failed", ex);
            }

            var options = BuildHostOptions();
            if (!EnsureHostOwnership())
            {
                _activeHostOptions = null;
                AppLog.Info(
                    "Host",
                    "Hosting in this window skipped because another Drishti host (Windows service or headless mode) is active in this Windows session.");
                RefreshHostUi();
            }
            else
            {
                try
                {
                    await _host.StartAsync(options);
                    _activeHostOptions = options;
                    RefreshHostUi();
                    AppLog.Info(
                        "Host",
                        $"Hosting started (relay={(options.EnableRelay ? "on" : "off")}, direct={(options.EnableDirectListener ? $"on port {options.DirectPort}" : "off")}, lan={(options.EnableLanDiscovery ? "on" : "off")}, accept={(options.AllowIncoming ? "on" : "off")}).");
                }
                catch (Exception ex)
                {
                    _activeHostOptions = null;
                    ReleaseHostLease();
                    Home.Refresh(_host.Status, _settings.AllowIncoming, _settings.UnattendedEnabled);
                    AppLog.Error("Host", "Host start failed", ex);
                    System.Diagnostics.Debug.WriteLine($"Host start failed: {ex}");
                }
            }
        }
        finally
        {
            _applySettingsGate.Release();
        }

        // Automatic update checks are opt-in; when enabled, catch up on startup if due.
        Settings.Update.StartAutomaticChecks();
    }

    /// <summary>Saves the current settings, applies the theme, and restarts hosting only if hosting options changed.</summary>
    public async Task ApplySettingsAsync()
    {
        await _applySettingsGate.WaitAsync();
        try
        {
            _store.Save(_settings);
            ApplyTheme();
            Connect.SyncFromSettings();
            Settings.LoadFromSettings();

            var options = BuildHostOptions();
            if (!EnsureHostOwnership())
            {
                _activeHostOptions = null;
            }
            else if (!_host.IsRunning || !HostOptionsComparer.Equals(_activeHostOptions, options))
            {
                try
                {
                    await _host.StartAsync(options);
                    _activeHostOptions = options;
                    AppLog.Info("Host", "Hosting restarted with updated settings.");
                }
                catch (Exception ex)
                {
                    _activeHostOptions = null;
                    AppLog.Error("Host", "Hosting restart failed", ex);
                    throw;
                }
            }

            RefreshHostUi();
        }
        finally
        {
            _applySettingsGate.Release();
        }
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
        _host.FileOfferRequested -= OnHostFileOfferRequested;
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
        finally
        {
            ReleaseHostLease();
        }
    }

    private HostOptions BuildHostOptions() => HostOptions.FromSettings(_settings) with { Version = _version };

    private bool EnsureHostOwnership()
    {
        if (_externalHostActive)
        {
            if (_hostPresence.IsActive)
            {
                return false;
            }

            _externalHostActive = false;
        }

        if (_hostLease is not null)
        {
            return true;
        }

        if (_hostPresence.IsActive)
        {
            _externalHostActive = true;
            return false;
        }

        _hostLease = _hostPresence.TryAcquire();
        if (_hostLease is null)
        {
            _externalHostActive = true;
            return false;
        }

        return true;
    }

    private void ReleaseHostLease()
    {
        _hostLease?.Dispose();
        _hostLease = null;
    }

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
    /// secret). When <paramref name="newSecret"/> is supplied after an authentication failure it
    /// is used only for this attempt and kept in memory for the new session. Returns success or
    /// an error with an authentication-failure flag.
    /// </summary>
    private async Task<ReconnectAttemptResult> ReconnectLastAsync(string? newSecret = null)
    {
        var request = _lastOutgoingRequest;
        if (request is null)
        {
            return ReconnectAttemptResult.Fail("There is no recent session to reconnect.");
        }

        if (_reconnecting)
        {
            return ReconnectAttemptResult.Fail("A reconnect attempt is already in progress.");
        }

        var attempt = request;
        if (!string.IsNullOrWhiteSpace(newSecret))
        {
            var secret = request.AuthMode == ControlTypes.AuthCode
                ? OneTimeCode.Normalize(newSecret)
                : newSecret.Trim();
            attempt = new ControllerConnectRequest
            {
                Mode = request.Mode,
                Target = request.Target,
                Secret = secret,
                AuthMode = request.AuthMode,
                ControllerName = request.ControllerName,
                ViewOnly = request.ViewOnly,
                RelayUrl = request.RelayUrl,
                ProxyUrl = request.ProxyUrl,
                DirectPort = request.DirectPort,
                ConnectTimeout = request.ConnectTimeout,
                ApprovalTimeout = request.ApprovalTimeout,
                EnableP2P = request.EnableP2P,
                P2PTimeout = request.P2PTimeout,
                ReceivedFilesDirectory = request.ReceivedFilesDirectory,
            };
        }

        _reconnecting = true;
        var controller = new ControllerService();
        try
        {
            AppLog.Info(
                "Connect",
                $"Reconnecting to {infoHostLabel(attempt)} via {(attempt.Mode == ConnectionMode.Direct ? "direct" : "relay")}.");
            var result = await controller.ConnectAsync(attempt);
            if (!result.Success || result.Info is null)
            {
                await controller.DisposeAsync();
                var authFailed = result.ErrorCode == HandshakeErrors.AuthFailed;
                return ReconnectAttemptResult.Fail(
                    result.ErrorMessage ?? "The connection could not be established.",
                    authenticationFailed: authFailed);
            }

            if (!ReferenceEquals(attempt, request))
            {
                _lastOutgoingRequest = attempt;
            }

            OnControllerConnected(controller, result.Info, attempt);
            return ReconnectAttemptResult.Ok;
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
            return ReconnectAttemptResult.Fail(ex.Message);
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

    private void OnHostFileOfferRequested(HostFileOfferPrompt prompt)
    {
        if (_disposed)
        {
            prompt.Decline();
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            var handler = HostFileOfferRequested;
            if (handler is null || _disposed)
            {
                prompt.Decline();
                return;
            }

            handler(prompt);
        });
    }

    private void OnHostChatMessageAdded(Guid sessionId, HostChatMessage message)
    {
        if (!message.FromController || _disposed)
        {
            return;
        }

        var session = _host.Status.Sessions.FirstOrDefault(s => s.Id == sessionId);
        var name = session?.ControllerName ?? "a remote session";
        var notice = $"New chat message from {name}.";
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            // Ignore a queued chat notice if the session ended before the UI callback ran.
            if (!_host.Status.Sessions.Any(s => s.Id == sessionId))
            {
                return;
            }

            _chatNoticeSessionId = sessionId;
            _chatNoticeText = notice;
            Home.ShowNotice(notice);
        });
    }

    private void OpenHostChat(ActiveHostSession session)
    {
        _chatNoticeSessionId = null;
        _chatNoticeText = string.Empty;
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
        if (_externalHostActive)
        {
            status = status with
            {
                Running = false,
                AcceptingConnections = false,
                DeviceId = _settings.DeviceId,
                DisplayName = _settings.EffectiveDisplayName,
                DirectPort = _settings.DirectPort,
                DirectListening = false,
                DirectError = null,
                RelayState = RelayConnectionState.Disabled,
                RelayMessage = null,
                CanCheckRelay = false,
                LanDiscoveryActive = false,
                SecurityCode = string.Empty,
                SecurityCodeExpiresAtUtc = default,
                Sessions = [],
                LanDevices = [],
            };
        }

        var unattended = _settings.UnattendedEnabled && _settings.GetUnattendedVerifier() is not null;
        Home.SetExternalHostState(_externalHostActive);
        var shareRelayUrl = !_externalHostActive && _settings.EnableRelay ? _settings.RelayUrl : null;
        Home.Refresh(status, _settings.AllowIncoming, unattended, shareRelayUrl);

        var sessions = status.Sessions;
        if (_chatNoticeSessionId is Guid chatNoticeSession &&
            !sessions.Any(s => s.Id == chatNoticeSession))
        {
            if (Home.Notice == _chatNoticeText)
            {
                Home.ClearNotice();
            }

            _chatNoticeSessionId = null;
            _chatNoticeText = string.Empty;
        }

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
}
