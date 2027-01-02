using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using DrishtiRemote.Core.Net;
using DrishtiRemote.Core.Platform;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Security;
using DrishtiRemote.Core.Session;
using DrishtiRemote.Core.Storage;
using DrishtiRemote.Core.Transport;

namespace DrishtiRemote.Core.Services;

/// <summary>
/// The host side of Drishti Remote. Owns the direct TCP listener, the optional relay
/// registration, LAN discovery, one-time-code rotation, consent prompts, and active sessions.
/// Platform capabilities come from Core abstractions, so the service is fully testable with fakes.
/// </summary>
public sealed class HostService : IAsyncDisposable
{
    private const int MaxConcurrentHandshakes = 16;
    private const int MaxActiveSessions = 16;
    private const int MaxAuthFailuresPerWindow = 5;
    private const int AttendedFailuresBeforeOtpRotate = 3;
    private const int MaxTrackedAuthSources = 512;
    private static readonly TimeSpan AuthFailureWindow = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan AuthLockoutDuration = TimeSpan.FromSeconds(30);

    private readonly IScreenCapture _capture;
    private readonly IInputSink _input;
    private readonly IClipboardAccess _clipboard;
    private readonly Func<IAudioCapture?>? _audioCaptureFactory;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<Guid, ActiveHostSession> _sessions = new();
    private readonly ConcurrentDictionary<Guid, SecureSession> _liveSessions = new();
    private readonly ConcurrentDictionary<Guid, HostSessionRunner> _runners = new();
    private readonly object _chatGate = new();
    private readonly Dictionary<Guid, List<HostChatMessage>> _chatHistory = new();
    private readonly Dictionary<Guid, int> _unreadChat = new();
    private readonly Dictionary<string, AuthFailureBucket> _authFailureBuckets = new(StringComparer.Ordinal);
    private int _consecutiveAttendedFailures;

    private HostOptions _options = new();
    private CancellationTokenSource? _cts;
    private TcpListener? _listener;
    private Task? _acceptLoop;
    private Task? _relayLoop;
    private Task? _codeLoop;
    private Task? _lanLoop;
    private RelayClient? _relayClient;
    private LanDiscoveryAnnouncer? _announcer;
    private LanDiscoveryListener? _lanListener;
    private SemaphoreSlim? _handshakeGate;

    private bool _running;
    private volatile bool _directListening;
    private string? _directError;
    private RelayConnectionState _relayState = RelayConnectionState.Disabled;
    private string? _relayMessage;
    private bool _relayAttemptRunning;
    private long _relayAttemptGeneration;
    private string _code = OneTimeCode.Generate();
    private DateTimeOffset _codeExpiresAtUtc;
    private DiscoveredDevice[] _lanDevices = [];
    private bool _lanActive;

    public HostService(
        IScreenCapture capture,
        IInputSink input,
        IClipboardAccess clipboard,
        Func<IAudioCapture?>? audioCaptureFactory = null)
    {
        _capture = capture ?? throw new ArgumentNullException(nameof(capture));
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _clipboard = clipboard ?? throw new ArgumentNullException(nameof(clipboard));
        _audioCaptureFactory = audioCaptureFactory;
    }

    /// <summary>Raised (on a background thread) whenever status, sessions, code, or LAN devices change.</summary>
    public event Action? StateChanged;

    /// <summary>
    /// Raised (on a background thread) when an attended connection passed SRP and needs host
    /// approval. Subscribe before starting the service; if nobody handles the prompt it is denied.
    /// </summary>
    public event Action<ConsentPrompt>? ConsentRequested;

    /// <summary>
    /// Raised (on a background thread) when a controller offers a regular file and the host is
    /// set to ask first. Subscribe and call <see cref="HostFileOfferPrompt.Accept"/> or
    /// <see cref="HostFileOfferPrompt.Decline"/>; no handler declines the offer.
    /// </summary>
    public event Action<HostFileOfferPrompt>? FileOfferRequested;

    /// <summary>Raised when a session ends (or a connection attempt fails late). Persist via SettingsStore.</summary>
    public event Action<SessionHistoryEntry>? HistoryRecorded;

    /// <summary>Raised when a chat line is added to a session transcript (incoming or outgoing).</summary>
    public event Action<Guid, HostChatMessage>? ChatMessageAdded;

    public string CurrentCode
    {
        get
        {
            lock (_gate)
            {
                return _code;
            }
        }
    }

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _running;
            }
        }
    }

    public HostStatus Status
    {
        get
        {
            lock (_gate)
            {
                var sessions = _sessions.Values
                    .OrderBy(s => s.ConnectedAtUtc)
                    .Select(s =>
                    {
                        var unread = GetUnreadChatCount(s.Id);
                        return unread == s.UnreadChatCount ? s : s with { UnreadChatCount = unread };
                    })
                    .ToArray();
                return new HostStatus
                {
                    Running = _running,
                    AcceptingConnections = _running && _options.AllowIncoming,
                    DeviceId = _options.DeviceId,
                    DisplayName = _options.DisplayName,
                    DirectListening = _directListening,
                    DirectPort = _options.DirectPort,
                    DirectError = _directError,
                    RelayState = _relayState,
                    RelayMessage = _relayMessage,
                    CanCheckRelay =
                        _running &&
                        _options.AllowIncoming &&
                        _options.EnableRelay &&
                        !_relayAttemptRunning &&
                        EndpointParser.TryNormalizeRelayUrl(_options.RelayUrl, out var configuredRelayUrl) &&
                        configuredRelayUrl is not null,
                    LanDiscoveryActive = _lanActive,
                    SecurityCode = _code,
                    SecurityCodeExpiresAtUtc = _codeExpiresAtUtc,
                    Sessions = sessions,
                    LanDevices = _lanDevices,
                };
            }
        }
    }

    public async Task StartAsync(HostOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);

            var cts = new CancellationTokenSource();
            lock (_gate)
            {
                _options = options;
                _cts = cts;
                _running = true;
                _code = OneTimeCode.Generate();
                _codeExpiresAtUtc = DateTimeOffset.UtcNow + options.CodeRotationInterval;
                _handshakeGate = new SemaphoreSlim(MaxConcurrentHandshakes, MaxConcurrentHandshakes);
                _directListening = false;
                _directError = null;
                _relayState = RelayConnectionState.Disabled;
                _relayMessage = null;
                _relayAttemptRunning = false;
                _relayAttemptGeneration++;
                _lanActive = false;
                _lanDevices = [];
                _authFailureBuckets.Clear();
                _consecutiveAttendedFailures = 0;
            }

            if (options.AllowIncoming)
            {
                if (options.EnableDirectListener)
                {
                    StartDirectListener(options, cts.Token);
                }

                if (options.EnableLanDiscovery)
                {
                    StartLan(options, cts.Token);
                }

                if (options.EnableRelay &&
                    EndpointParser.TryNormalizeRelayUrl(options.RelayUrl, out var relayUrl) &&
                    relayUrl is not null)
                {
                    lock (_gate)
                    {
                        if (_running && ReferenceEquals(_cts, cts))
                        {
                            StartRelayAttemptLocked(relayUrl, options, cts);
                        }
                    }
                }
            }

            var codeLoop = Task.Run(() => CodeRotationLoopAsync(cts.Token), CancellationToken.None);
            lock (_gate)
            {
                _codeLoop = codeLoop;
            }
        }
        finally
        {
            _lifecycle.Release();
        }

        NotifyStateChanged();
    }

    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task StopCoreAsync()
    {
        CancellationTokenSource? cts;
        TcpListener? listener;
        RelayClient? relayClient;
        LanDiscoveryAnnouncer? announcer;
        LanDiscoveryListener? lanListener;
        Task?[] tasks;

        lock (_gate)
        {
            cts = _cts;
            _cts = null;
            listener = _listener;
            _listener = null;
            relayClient = _relayClient;
            _relayClient = null;
            announcer = _announcer;
            _announcer = null;
            lanListener = _lanListener;
            _lanListener = null;
            tasks = [_acceptLoop, _relayLoop, _codeLoop, _lanLoop];
            _acceptLoop = null;
            _relayLoop = null;
            _codeLoop = null;
            _lanLoop = null;
            _handshakeGate = null;

            foreach (var session in _liveSessions.Values)
            {
                try
                {
                    session.Abort();
                }
                catch
                {
                    // ignored
                }
            }

            _liveSessions.Clear();
            _runners.Clear();
            _sessions.Clear();
            lock (_chatGate)
            {
                _chatHistory.Clear();
                _unreadChat.Clear();
            }

            _running = false;
            _directListening = false;
            _directError = null;
            _relayState = RelayConnectionState.Disabled;
            _relayMessage = null;
            _relayAttemptRunning = false;
            _relayAttemptGeneration++;
            _lanActive = false;
            _lanDevices = [];
        }

        try
        {
            cts?.Cancel();
        }
        catch
        {
            // ignored
        }

        try
        {
            listener?.Stop();
        }
        catch
        {
            // ignored
        }

        if (relayClient is not null)
        {
            try
            {
                await relayClient.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // ignored
            }
        }

        if (announcer is not null)
        {
            try
            {
                await announcer.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // ignored
            }
        }

        if (lanListener is not null)
        {
            try
            {
                await lanListener.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // ignored
            }
        }

        try
        {
            var pending = tasks.Where(t => t is not null).Select(t => t!).ToArray();
            if (pending.Length > 0)
            {
                await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
            }
        }
        catch
        {
            // Tasks may have ended with cancellation or a disposed socket.
        }

        try
        {
            cts?.Dispose();
        }
        catch
        {
            // ignored
        }

        NotifyStateChanged();
    }

    /// <summary>
    /// Starts one manual relay connection attempt (the Home page "Check relay" action). Returns
    /// false when hosting is not running, relay is disabled/unconfigured, or an attempt is active.
    /// </summary>
    public bool CheckRelay()
    {
        var started = false;
        lock (_gate)
        {
            if (_running &&
                _cts is not null &&
                _options.AllowIncoming &&
                _options.EnableRelay &&
                !_relayAttemptRunning &&
                EndpointParser.TryNormalizeRelayUrl(_options.RelayUrl, out var relayUrl) &&
                relayUrl is not null)
            {
                StartRelayAttemptLocked(relayUrl, _options, _cts);
                started = true;
            }
        }

        if (started)
        {
            NotifyStateChanged();
        }

        return started;
    }

    /// <summary>Generates a fresh one-time code immediately (e.g. the Refresh button in the UI).</summary>
    public string RotateCode()
    {
        RotateCodeInternal();
        return CurrentCode;
    }

    /// <summary>Ends every active host session (used by the "End session" banner button).</summary>
    public void DisconnectAllSessions()
    {
        foreach (var session in _liveSessions.Values)
        {
            try
            {
                session.Abort();
            }
            catch
            {
                // ignored
            }
        }
    }

    /// <summary>
    /// Sends a local file from this host to the controller connected under <paramref name="sessionId"/>.
    /// The controller receives an offer prompt before any file data is sent.
    /// </summary>
    public Task<FileTransferResult> SendFileAsync(
        Guid sessionId,
        string localPath,
        IProgress<FileTransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!_runners.TryGetValue(sessionId, out var runner))
        {
            return Task.FromResult(FileTransferResult.Fail("That session is no longer active."));
        }

        return runner.SendFileAsync(localPath, progress, cancellationToken);
    }

    /// <summary>Pauses or resumes the active host-to-controller file send for <paramref name="sessionId"/>.</summary>
    public bool SetFileSendPaused(Guid sessionId, bool paused)
    {
        return _runners.TryGetValue(sessionId, out var runner) && runner.SetOutgoingFilePaused(paused);
    }

    /// <summary>Sends an encrypted chat message to the controller connected under <paramref name="sessionId"/>.</summary>
    public async Task<ChatSendResult> SendChatAsync(Guid sessionId, string text, CancellationToken cancellationToken = default)
    {
        if (!ChatRules.TryNormalize(text, out var normalized, out var error))
        {
            return ChatSendResult.Fail(error ?? "Enter a message to send.");
        }

        if (!_runners.TryGetValue(sessionId, out var runner))
        {
            return ChatSendResult.Fail("That session is no longer active.");
        }

        var result = await runner.SendChatAsync(normalized, cancellationToken).ConfigureAwait(false);
        if (!result.Success)
        {
            return result;
        }

        AddChatMessage(sessionId, new HostChatMessage(false, normalized, DateTimeOffset.UtcNow));
        return ChatSendResult.Ok();
    }

    /// <summary>Returns a snapshot of the retained chat transcript for a session (oldest first).</summary>
    public IReadOnlyList<HostChatMessage> GetChatHistory(Guid sessionId)
    {
        lock (_chatGate)
        {
            return _chatHistory.TryGetValue(sessionId, out var history) ? history.ToArray() : [];
        }
    }

    /// <summary>Number of unread controller chat messages for a session.</summary>
    public int GetUnreadChatCount(Guid sessionId)
    {
        lock (_chatGate)
        {
            return _unreadChat.TryGetValue(sessionId, out var count) ? count : 0;
        }
    }

    /// <summary>Marks all controller chat messages for a session as read.</summary>
    public void MarkChatRead(Guid sessionId)
    {
        var changed = false;
        lock (_chatGate)
        {
            if (_unreadChat.TryGetValue(sessionId, out var count) && count > 0)
            {
                _unreadChat[sessionId] = 0;
                changed = true;
            }
        }

        if (changed)
        {
            NotifyStateChanged();
        }
    }

    private void AddChatMessage(Guid sessionId, HostChatMessage message)
    {
        var stored = false;
        lock (_chatGate)
        {
            if (!_sessions.ContainsKey(sessionId))
            {
                return;
            }

            if (!_chatHistory.TryGetValue(sessionId, out var history))
            {
                history = [];
                _chatHistory[sessionId] = history;
            }

            history.Add(message);
            if (history.Count > ChatRules.MaxHistoryEntries)
            {
                history.RemoveRange(0, history.Count - ChatRules.MaxHistoryEntries);
            }

            if (message.FromController)
            {
                _unreadChat.TryGetValue(sessionId, out var unread);
                _unreadChat[sessionId] = unread + 1;
            }

            stored = true;
        }

        if (!stored)
        {
            return;
        }

        try
        {
            ChatMessageAdded?.Invoke(sessionId, message);
        }
        catch
        {
            // Subscriber failures must not disrupt the session receive loop.
        }

        NotifyStateChanged();
    }

    private void RotateCodeInternal()
    {
        lock (_gate)
        {
            _code = OneTimeCode.Generate();
            _codeExpiresAtUtc = DateTimeOffset.UtcNow + _options.CodeRotationInterval;
        }

        NotifyStateChanged();
    }

    private async Task CodeRotationLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TimeSpan delay;
            lock (_gate)
            {
                delay = _codeExpiresAtUtc - DateTimeOffset.UtcNow;
            }

            if (delay < TimeSpan.FromMilliseconds(200))
            {
                delay = TimeSpan.FromMilliseconds(200);
            }
            else if (delay > TimeSpan.FromSeconds(15))
            {
                delay = TimeSpan.FromSeconds(15);
            }

            try
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            var rotated = false;
            lock (_gate)
            {
                if (DateTimeOffset.UtcNow >= _codeExpiresAtUtc)
                {
                    _code = OneTimeCode.Generate();
                    _codeExpiresAtUtc = DateTimeOffset.UtcNow + _options.CodeRotationInterval;
                    rotated = true;
                }
            }

            if (rotated)
            {
                NotifyStateChanged();
            }
        }
    }

    private void StartDirectListener(HostOptions options, CancellationToken ct)
    {
        try
        {
            var listener = CreateDirectListener(options.ListenAddress, options.DirectPort);
            var acceptLoop = Task.Run(() => AcceptLoopAsync(listener, ct), CancellationToken.None);
            lock (_gate)
            {
                _listener = listener;
                _acceptLoop = acceptLoop;
                _directListening = true;
                _directError = null;
            }
        }
        catch (SocketException ex)
        {
            lock (_gate)
            {
                _directListening = false;
                _directError = $"Direct port {options.DirectPort} is unavailable ({ex.SocketErrorCode}). Relay connections may still work.";
            }
        }
    }

    private static TcpListener CreateDirectListener(IPAddress address, int port)
    {
        if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
        {
            // Prefer a dual-stack IPv6 wildcard socket so IPv4 and IPv6 direct connections
            // share one listener (the Home page advertises both address families).
            try
            {
                var dual = new TcpListener(IPAddress.IPv6Any, port);
                dual.Server.DualMode = true;
                dual.Start();
                return dual;
            }
            catch (Exception ex) when (ex is SocketException or NotSupportedException)
            {
                // Fall back to IPv4-only when IPv6 is unavailable.
            }
        }

        var listener = new TcpListener(address, port);
        listener.Start();
        return listener;
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                try
                {
                    await Task.Delay(50, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                continue;
            }

            var transport = TcpTransport.FromConnectedClient(client);
            _ = Task.Run(() => HandleIncomingAsync(transport, ct), CancellationToken.None);
        }
    }

    private void StartLan(HostOptions options, CancellationToken ct)
    {
        try
        {
            var listener = new LanDiscoveryListener(excludeDeviceId: options.DeviceId, udpPort: options.LanDiscoveryPort);
            listener.Start();

            LanDiscoveryAnnouncer? announcer = null;
            if (options.EnableDirectListener)
            {
                announcer = new LanDiscoveryAnnouncer(
                    options.DeviceId,
                    options.DisplayName,
                    options.DirectPort,
                    options.Version,
                    options.Platform,
                    options.LanDiscoveryPort);
                announcer.Start();
            }

            var lanLoop = Task.Run(() => LanPollLoopAsync(listener, ct), CancellationToken.None);
            lock (_gate)
            {
                _lanListener = listener;
                _announcer = announcer;
                _lanActive = true;
                _lanLoop = lanLoop;
            }
        }
        catch (SocketException)
        {
            lock (_gate)
            {
                _lanActive = false;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException)
        {
            lock (_gate)
            {
                _lanActive = false;
            }
        }
    }

    private async Task LanPollLoopAsync(LanDiscoveryListener listener, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
                var devices = listener.GetDevices().ToArray();
                var changed = false;
                lock (_gate)
                {
                    if (_cts is not null && !DevicesEqual(_lanDevices, devices))
                    {
                        _lanDevices = devices;
                        changed = true;
                    }
                }

                if (changed)
                {
                    NotifyStateChanged();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped.
        }
        catch
        {
            // Discovery polling must never crash the host.
        }
    }

    private static bool DevicesEqual(DiscoveredDevice[] left, DiscoveredDevice[] right)
    {
        if (left.Length != right.Length)
        {
            return false;
        }

        for (var i = 0; i < left.Length; i++)
        {
            if (left[i].DeviceId != right[i].DeviceId ||
                !left[i].Address.Equals(right[i].Address) ||
                left[i].DirectPort != right[i].DirectPort ||
                left[i].Name != right[i].Name)
            {
                return false;
            }
        }

        return true;
    }

    private void StartRelayAttemptLocked(Uri relayUrl, HostOptions options, CancellationTokenSource cts)
    {
        var generation = ++_relayAttemptGeneration;
        _relayAttemptRunning = true;
        _relayState = RelayConnectionState.Connecting;
        _relayMessage = "Connecting to relay…";
        _relayLoop = Task.Run(() => RelayAttemptAsync(generation, relayUrl, options, cts.Token), CancellationToken.None);
    }

    private async Task RelayAttemptAsync(long generation, Uri relayUrl, HostOptions options, CancellationToken ct)
    {
        RelayClient? client = null;
        try
        {
            client = new RelayClient(relayUrl, RelayClientRole.Host, options.DeviceId, options.DisplayName, options.Platform, options.Version, supportsP2P: options.EnableP2P, proxyUrl: options.ProxyUrl);
            var activeClient = client;
            var closed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            activeClient.ConnectionClosed += reason => closed.TrySetResult(reason);
            activeClient.SessionOpened += transport => _ = Task.Run(() => HandleIncomingAsync(transport, ct), CancellationToken.None);

            lock (_gate)
            {
                if (_cts is null || !_running)
                {
                    return;
                }

                _relayClient = activeClient;
            }

            try
            {
                await activeClient.ConnectAndRegisterAsync(ct).ConfigureAwait(false);
            }
            catch (RelayException ex)
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                SetRelayState(
                    RelayConnectionState.Error,
                    ex.Code == SignalTypes.ErrIdTaken
                        ? "This device ID is already online on the relay. Generate a new ID in Settings, or stop the other instance."
                        : ex.Message);
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                {
                    SetRelayState(RelayConnectionState.Error, $"Relay error: {ex.Message}");
                }

                return;
            }

            // Registered successfully; stay connected until the relay closes the socket.
            SetRelayState(RelayConnectionState.Online, "Connected");

            var reason = await closed.Task.ConfigureAwait(false);
            if (!ct.IsCancellationRequested)
            {
                SetRelayState(RelayConnectionState.Error, $"Relay connection lost ({reason}).");
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                SetRelayState(RelayConnectionState.Error, $"Relay error: {ex.Message}");
            }
        }
        finally
        {
            if (client is not null)
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_relayClient, client))
                    {
                        _relayClient = null;
                    }
                }

                await SafeDisposeAsync(client).ConfigureAwait(false);
            }

            var changed = false;
            lock (_gate)
            {
                if (_relayAttemptGeneration == generation && _relayAttemptRunning)
                {
                    _relayAttemptRunning = false;
                    changed = true;
                }
            }

            if (changed)
            {
                NotifyStateChanged();
            }
        }
    }

    private void SetRelayState(RelayConnectionState state, string? message)
    {
        var changed = false;
        lock (_gate)
        {
            if (!_running)
            {
                return;
            }

            if (_relayState != state || _relayMessage != message)
            {
                _relayState = state;
                _relayMessage = message;
                changed = true;
            }
        }

        if (changed)
        {
            NotifyStateChanged();
        }
    }

    private async Task HandleIncomingAsync(ITransport transport, CancellationToken serviceToken)
    {
        var gate = _handshakeGate;
        if (gate is null)
        {
            await SafeDisposeAsync(transport).ConfigureAwait(false);
            return;
        }

        var acquired = false;
        try
        {
            acquired = await gate.WaitAsync(0, CancellationToken.None).ConfigureAwait(false);
            if (!acquired)
            {
                await SafeDisposeAsync(transport).ConfigureAwait(false);
                return;
            }

            HostOptions options;
            lock (_gate)
            {
                options = _options;
            }

            if (!_running || !options.AllowIncoming)
            {
                return;
            }

            var authSourceKey = GetAuthSourceKey(transport);
            if (IsAuthLockedOut(authSourceKey) || _sessions.Count >= MaxActiveSessions)
            {
                return;
            }

            if (transport is RelaySessionTransport relayTransport &&
                options.EnableP2P &&
                relayTransport.SupportsP2P &&
                relayTransport.UdpReflectorPort is int udpPort &&
                udpPort > 0 &&
                Uri.TryCreate(options.RelayUrl, UriKind.Absolute, out var relayUri))
            {
                var negotiation = await P2PNegotiator.TryUpgradeAsync(
                    relayTransport,
                    isHost: true,
                    relayUri,
                    udpPort,
                    options.P2PTimeout,
                    serviceToken).ConfigureAwait(false);
                if (negotiation.Upgraded && !negotiation.RetainsRelay)
                {
                    await relayTransport.DisposeAsync().ConfigureAwait(false);
                }

                transport = negotiation.Transport;
            }

            var authOptions = new HostAuthOptions
            {
                AllowAttended = options.AllowAttended,
                OneTimeCodeProvider = () => CurrentCode,
                AllowUnattended = options.UnattendedVerifier is not null,
                UnattendedVerifier = options.UnattendedVerifier,
            };

            var result = await SessionHandshake.AcceptAsHostAsync(
                transport,
                authOptions,
                ApproveAsync,
                serviceToken,
                approvalTimeout: options.ApprovalTimeout).ConfigureAwait(false);

            gate.Release();
            acquired = false;

            if (!result.Success || result.Session is null)
            {
                if (result.ErrorCode == HandshakeErrors.AuthFailed)
                {
                    RecordAuthFailure(authSourceKey, result.AuthMode);
                }

                if (!string.IsNullOrEmpty(result.ErrorCode) &&
                    result.ErrorCode is not (HandshakeErrors.ConnectionClosed or HandshakeErrors.Timeout))
                {
                    RecordHistory("incoming", result.ControllerName, transport.Kind, result.AuthMode, result.ErrorCode!, 0);
                }

                await SafeDisposeAsync(transport).ConfigureAwait(false);
                return;
            }

            ResetAuthFailures(authSourceKey);

            if (result.AuthMode == ControlTypes.AuthCode)
            {
                // A successful attended session consumes the current one-time code.
                RotateCodeInternal();
            }

            if (_sessions.Count >= MaxActiveSessions)
            {
                await SafeDisposeAsync(result.Session).ConfigureAwait(false);
                await SafeDisposeAsync(transport).ConfigureAwait(false);
                return;
            }

            await RunHostSessionAsync(transport, result.Session, result, options, serviceToken).ConfigureAwait(false);
        }
        catch
        {
            await SafeDisposeAsync(transport).ConfigureAwait(false);
        }
        finally
        {
            if (acquired)
            {
                gate.Release();
            }
        }
    }

    private async Task RunHostSessionAsync(
        ITransport transport,
        SecureSession session,
        HostHandshakeResult result,
        HostOptions options,
        CancellationToken serviceToken)
    {
        var id = Guid.NewGuid();
        var info = new ActiveHostSession(id, result.ControllerName, result.AuthMode, transport.Kind, DateTimeOffset.UtcNow, result.ViewOnly);
        var outcome = "completed";
        var started = DateTimeOffset.UtcNow;
        try
        {
            IAudioCapture? audioCapture = null;
            if (options.ShareAudio && _audioCaptureFactory is not null)
            {
                try
                {
                    audioCapture = _audioCaptureFactory();
                }
                catch
                {
                    audioCapture = null;
                }
            }

            var runner = new HostSessionRunner(
                session,
                options,
                _capture,
                _input,
                _clipboard,
                result.ViewOnly,
                audioCapture,
                result.ControllerName,
                RequestFileOfferAsync,
                result.ControllerSupportsAdpcmAudio);
            runner.ChatMessageReceived += text => AddChatMessage(id, new HostChatMessage(true, text, DateTimeOffset.UtcNow));
            Action? onFailover = null;
            if (transport is FailoverTransport failoverTransport)
            {
                onFailover = () =>
                {
                    info = info with { TransportKind = TransportKind.Relay };
                    _sessions[id] = info;
                    NotifyStateChanged();
                };
                failoverTransport.SwitchedToFallback += onFailover;
            }

            _runners[id] = runner;
            _sessions[id] = info;
            _liveSessions[id] = session;
            NotifyStateChanged();
            outcome = await runner.RunAsync(serviceToken).ConfigureAwait(false);
            if (onFailover is not null && transport is FailoverTransport failover)
            {
                failover.SwitchedToFallback -= onFailover;
            }
        }
        catch
        {
            outcome = "error";
            try
            {
                session.Abort();
                await session.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // ignored
            }
        }
        finally
        {
            _runners.TryRemove(id, out _);
            _sessions.TryRemove(id, out _);
            _liveSessions.TryRemove(id, out _);
            lock (_chatGate)
            {
                _chatHistory.Remove(id);
                _unreadChat.Remove(id);
            }

            var duration = (int)Math.Max(0, (DateTimeOffset.UtcNow - started).TotalSeconds);
            RecordHistory("incoming", info.ControllerName, transport.Kind, info.AuthMode, outcome, duration);
            NotifyStateChanged();
        }
    }

    private async Task<bool> RequestFileOfferAsync(HostFileOfferPrompt prompt, CancellationToken cancellationToken)
    {
        var handler = FileOfferRequested;
        if (handler is null)
        {
            return false;
        }

        try
        {
            handler(prompt);
        }
        catch
        {
            return false;
        }

        return await prompt.WaitForDecisionAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> ApproveAsync(AuthContext context, CancellationToken cancellationToken)
    {
        var handler = ConsentRequested;
        if (handler is null)
        {
            return false;
        }

        TimeSpan timeout;
        lock (_gate)
        {
            timeout = _options.ApprovalTimeout;
        }

        var prompt = new ConsentPrompt(context, DateTimeOffset.UtcNow + timeout);
        try
        {
            handler(prompt);
        }
        catch
        {
            return false;
        }

        // Cancellation (approval timeout or host stop) completes the prompt as denied and throws
        // OperationCanceledException so the handshake reports approval_timeout correctly.
        return await prompt.WaitForDecisionAsync(cancellationToken).ConfigureAwait(false);
    }

    private void RecordHistory(string direction, string peerName, TransportKind kind, string authMode, string outcome, int durationSeconds)
    {
        var handler = HistoryRecorded;
        if (handler is null)
        {
            return;
        }

        var entry = new SessionHistoryEntry
        {
            Direction = direction,
            PeerName = string.IsNullOrWhiteSpace(peerName) ? "Unknown device" : peerName,
            Mode = kind switch
            {
                TransportKind.Relay => "relay",
                TransportKind.DirectUdp => "p2p",
                _ => "direct",
            },
            AuthMode = authMode,
            Outcome = outcome,
            DurationSeconds = durationSeconds,
        };

        try
        {
            handler(entry);
        }
        catch
        {
            // History listeners must not disrupt session cleanup.
        }
    }

    private static string GetAuthSourceKey(ITransport transport)
    {
        if (transport is RelaySessionTransport)
        {
            return "relay";
        }

        if (transport is TcpTransport tcp && !string.IsNullOrWhiteSpace(tcp.RemoteEndPoint))
        {
            if (IPEndPoint.TryParse(tcp.RemoteEndPoint, out var ep))
            {
                var ip = ep.Address.IsIPv4MappedToIPv6 ? ep.Address.MapToIPv4() : ep.Address;
                return "tcp:" + ip;
            }
        }

        if (transport is UdpTransport udp)
        {
            var ip = udp.RemoteEndPoint.Address.IsIPv4MappedToIPv6
                ? udp.RemoteEndPoint.Address.MapToIPv4()
                : udp.RemoteEndPoint.Address;
            return "udp:" + ip;
        }

        if (transport is FailoverTransport failover)
        {
            return GetAuthSourceKey(failover.PrimaryTransport);
        }

        return "unknown";
    }

    private bool IsAuthLockedOut(string sourceKey)
    {
        lock (_gate)
        {
            if (!_authFailureBuckets.TryGetValue(sourceKey, out var bucket))
            {
                return false;
            }

            var now = DateTimeOffset.UtcNow;
            if (now < bucket.LockedUntilUtc)
            {
                return true;
            }

            bucket.Prune(now - AuthFailureWindow);
            if (bucket.Failures.Count == 0 && bucket.LockedUntilUtc <= now)
            {
                _authFailureBuckets.Remove(sourceKey);
            }

            return false;
        }
    }

    private void RecordAuthFailure(string sourceKey, string authMode)
    {
        var rotateCode = false;
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            PruneAuthBucketsLocked(now);

            if (!_authFailureBuckets.TryGetValue(sourceKey, out var bucket))
            {
                if (_authFailureBuckets.Count >= MaxTrackedAuthSources)
                {
                    var oldestKey = _authFailureBuckets
                        .OrderBy(kvp => kvp.Value.LastActivityUtc)
                        .Select(kvp => kvp.Key)
                        .FirstOrDefault();
                    if (oldestKey is not null)
                    {
                        _authFailureBuckets.Remove(oldestKey);
                    }
                }

                bucket = new AuthFailureBucket();
                _authFailureBuckets[sourceKey] = bucket;
            }

            bucket.LastActivityUtc = now;
            bucket.Failures.Enqueue(now);
            bucket.Prune(now - AuthFailureWindow);
            if (bucket.Failures.Count >= MaxAuthFailuresPerWindow)
            {
                bucket.LockedUntilUtc = now + AuthLockoutDuration;
                bucket.Failures.Clear();
            }

            if (authMode == ControlTypes.AuthCode)
            {
                _consecutiveAttendedFailures++;
                if (_consecutiveAttendedFailures >= AttendedFailuresBeforeOtpRotate)
                {
                    _consecutiveAttendedFailures = 0;
                    _code = OneTimeCode.Generate();
                    _codeExpiresAtUtc = now + _options.CodeRotationInterval;
                    rotateCode = true;
                }
            }
        }

        if (rotateCode)
        {
            NotifyStateChanged();
        }
    }

    private void ResetAuthFailures(string sourceKey)
    {
        lock (_gate)
        {
            _authFailureBuckets.Remove(sourceKey);
            _consecutiveAttendedFailures = 0;
        }
    }

    private void PruneAuthBucketsLocked(DateTimeOffset now)
    {
        if (_authFailureBuckets.Count < MaxTrackedAuthSources / 2)
        {
            return;
        }

        var cutoff = now - AuthFailureWindow;
        List<string>? remove = null;
        foreach (var (key, bucket) in _authFailureBuckets)
        {
            bucket.Prune(cutoff);
            if (bucket.Failures.Count == 0 && bucket.LockedUntilUtc <= now)
            {
                (remove ??= []).Add(key);
            }
        }

        if (remove is not null)
        {
            foreach (var key in remove)
            {
                _authFailureBuckets.Remove(key);
            }
        }
    }

    private sealed class AuthFailureBucket
    {
        public Queue<DateTimeOffset> Failures { get; } = new();
        public DateTimeOffset LockedUntilUtc { get; set; } = DateTimeOffset.MinValue;
        public DateTimeOffset LastActivityUtc { get; set; } = DateTimeOffset.MinValue;

        public void Prune(DateTimeOffset cutoff)
        {
            while (Failures.Count > 0 && Failures.Peek() < cutoff)
            {
                Failures.Dequeue();
            }
        }
    }

    private void NotifyStateChanged()
    {
        try
        {
            StateChanged?.Invoke();
        }
        catch
        {
            // UI listeners must not break the host loop.
        }
    }

    private static async Task SafeDisposeAsync(IAsyncDisposable disposable)
    {
        try
        {
            await disposable.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // ignored
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }
}
