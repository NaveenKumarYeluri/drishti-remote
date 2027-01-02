using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using DrishtiRemote.Core.Protocol;

namespace DrishtiRemote.Core.Transport;

public enum RelayClientRole
{
    Host,
    Controller,
}

public sealed class RelayException : Exception
{
    public RelayException(string code, string message)
        : base(message)
    {
        Code = code;
    }

    public string Code { get; }
}

/// <summary>
/// Persistent WebSocket client for the Drishti relay server.
/// Host role: register a device ID and receive incoming session transports through <see cref="SessionOpened"/>.
/// Controller role: open a single relayed session to a target device ID.
/// WebSocket send/receive order is preserved, which the AES-GCM channel relies on.
/// </summary>
public sealed class RelayClient : IAsyncDisposable
{
    private const int ReceiveBufferSize = 64 * 1024;
    private const int MaxMessageBytes = 24 * 1024 * 1024;

    private readonly Uri _url;
    private readonly RelayClientRole _role;
    private readonly string _deviceId;
    private readonly string _name;
    private readonly string _platform;
    private readonly string _version;
    private readonly bool _supportsP2P;
    private readonly IWebProxy? _proxy;
    private readonly ClientWebSocket _socket = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<Guid, RelaySessionTransport> _sessions = new();

    private Task? _receiveLoop;
    private TaskCompletionSource<SignalMessage>? _registerCompletion;
    private TaskCompletionSource<(SignalMessage? Created, SignalMessage? Failed)>? _connectCompletion;
    private int _completed;
    private int _disposed;

    public RelayClient(Uri url, RelayClientRole role, string? deviceId = null, string? name = null, string? platform = null, string? version = null, bool supportsP2P = false, string? proxyUrl = null)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (url.Scheme != "ws" && url.Scheme != "wss")
        {
            throw new ArgumentException("Relay URL must use ws:// or wss://.", nameof(url));
        }

        if (role == RelayClientRole.Host && string.IsNullOrWhiteSpace(deviceId))
        {
            throw new ArgumentException("Host role requires a device ID.", nameof(deviceId));
        }

        _url = BuildEndpoint(url, role);
        _role = role;
        _deviceId = deviceId ?? string.Empty;
        _name = string.IsNullOrWhiteSpace(name) ? "Windows PC" : name.Trim();
        _platform = string.IsNullOrWhiteSpace(platform) ? "windows" : platform.Trim();
        _version = string.IsNullOrWhiteSpace(version) ? "0.1.0" : version.Trim();
        _supportsP2P = supportsP2P;
        if (!ProxyRules.TryNormalizeProxyUrl(proxyUrl, out var normalizedProxy))
        {
            throw new ArgumentException("Proxy URL must be an http:// or https:// address without credentials or a path.", nameof(proxyUrl));
        }

        _proxy = ProxyRules.CreateWebProxy(normalizedProxy);
    }

    /// <summary>Raised on the receive loop when a controller opens a relayed session to this host.</summary>
    public event Action<RelaySessionTransport>? SessionOpened;

    /// <summary>Raised once when the WebSocket connection ends (peer close, network failure, or dispose).</summary>
    public event Action<string>? ConnectionClosed;

    public RelayClientRole Role => _role;

    public bool IsConnected => Volatile.Read(ref _completed) == 0 && _socket.State == WebSocketState.Open;

    /// <summary>Connects as a host, registers the device ID, and waits for confirmation.</summary>
    public async Task ConnectAndRegisterAsync(CancellationToken cancellationToken = default)
    {
        EnsureRole(RelayClientRole.Host);
        await ConnectSocketAsync(cancellationToken).ConfigureAwait(false);

        _registerCompletion = new TaskCompletionSource<SignalMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        await SendJsonAsync(new SignalMessage
        {
            Type = SignalTypes.Register,
            DeviceId = _deviceId,
            Name = _name,
            Platform = _platform,
            Version = _version,
            SupportsP2P = _supportsP2P ? true : null,
        }, cancellationToken).ConfigureAwait(false);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
        SignalMessage result;
        try
        {
            result = await _registerCompletion.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new RelayException("timeout", "The relay server did not respond in time.");
        }

        if (result.Type != SignalTypes.Registered)
        {
            throw new RelayException(result.Code ?? SignalTypes.ErrInvalidRequest, result.Message ?? "Relay registration failed.");
        }
    }

    /// <summary>Connects as a controller. Call <see cref="OpenSessionAsync"/> afterwards.</summary>
    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        EnsureRole(RelayClientRole.Controller);
        await ConnectSocketAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Relay URLs are configured as the server base (ws://host:47800); each role appends its own
    /// WebSocket endpoint. Callers that already pass /ws/host or /ws/control are normalized too.
    /// </summary>
    private static Uri BuildEndpoint(Uri url, RelayClientRole role)
    {
        var path = url.AbsolutePath.TrimEnd('/');
        foreach (var suffix in new[] { "/ws/host", "/ws/control" })
        {
            if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                path = path[..^suffix.Length];
                break;
            }
        }

        var rolePath = role == RelayClientRole.Host ? "/ws/host" : "/ws/control";
        return new UriBuilder(url) { Path = path + rolePath }.Uri;
    }

    private async Task ConnectSocketAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_socket.State != WebSocketState.None)
        {
            throw new InvalidOperationException("RelayClient is already connected or was disposed.");
        }

        try
        {
            _socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            if (_proxy is not null)
            {
                _socket.Options.Proxy = _proxy;
            }

            await _socket.ConnectAsync(_url, cancellationToken).ConfigureAwait(false);
        }
        catch (WebSocketException ex)
        {
            throw new RelayException("relay_unreachable", $"Could not connect to the relay server at {_url.Host}:{_url.Port}. {ex.Message}");
        }

        _receiveLoop = Task.Run(() => ReceiveLoopAsync());
    }

    /// <summary>Asks the relay to connect to a host ID and returns a session transport once the server pairs them.</summary>
    public async Task<RelaySessionTransport> OpenSessionAsync(string targetId, string controllerName, CancellationToken cancellationToken = default, bool supportsP2P = false)
    {
        EnsureRole(RelayClientRole.Controller);
        if (!IsConnected)
        {
            throw new RelayException("relay_unreachable", "Not connected to the relay server.");
        }

        if (string.IsNullOrWhiteSpace(targetId))
        {
            throw new ArgumentException("Target device ID is required.", nameof(targetId));
        }

        var completion = new TaskCompletionSource<(SignalMessage? Created, SignalMessage? Failed)>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref _connectCompletion, completion, null) is not null)
        {
            throw new InvalidOperationException("This RelayClient already has a pending connection request.");
        }

        var requestId = Guid.NewGuid().ToString("N");
        try
        {
            await SendJsonAsync(new SignalMessage
            {
                Type = SignalTypes.Connect,
                RequestId = requestId,
                TargetId = targetId.Trim(),
                ControllerName = string.IsNullOrWhiteSpace(controllerName) ? "Controller" : controllerName.Trim(),
                SupportsP2P = supportsP2P ? true : null,
            }, cancellationToken).ConfigureAwait(false);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));
            (SignalMessage? Created, SignalMessage? Failed) result;
            try
            {
                result = await completion.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new RelayException("timeout", "The relay server did not respond to the connection request.");
            }

            if (result.Created is null)
            {
                var failed = result.Failed;
                throw new RelayException(failed?.Code ?? "connect_failed", failed?.Message ?? "The connection request failed.");
            }

            if (!Guid.TryParse(result.Created.SessionId, out var sessionId))
            {
                throw new RelayException("protocol_error", "The relay server returned an invalid session ID.");
            }

            var transport = new RelaySessionTransport(
                this,
                sessionId,
                isHostSide: false,
                controllerName: controllerName,
                hostName: result.Created.HostName ?? "Remote PC",
                supportsP2P: result.Created.P2P == true,
                udpReflectorPort: result.Created.UdpPort);
            if (!_sessions.TryAdd(sessionId, transport))
            {
                throw new RelayException("protocol_error", "A duplicate relay session was created.");
            }

            return transport;
        }
        finally
        {
            Interlocked.CompareExchange(ref _connectCompletion, null, completion);
        }
    }

    internal async Task SendRelayTextAsync(Guid sessionId, string text, CancellationToken cancellationToken)
    {
        if (!IsConnected)
        {
            throw new RelayException("connection_closed", "Relay connection is closed.");
        }

        var data = Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        await SendJsonAsync(new SignalMessage
        {
            Type = SignalTypes.Relay,
            SessionId = sessionId.ToString("N"),
            Data = data,
        }, cancellationToken).ConfigureAwait(false);
    }

    internal async Task SendRelayBinaryAsync(Guid sessionId, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        if (!IsConnected)
        {
            throw new RelayException("connection_closed", "Relay connection is closed.");
        }

        var frame = RelayFraming.Wrap(sessionId, data.Span);
        await SendRawAsync(frame, WebSocketMessageType.Binary, cancellationToken).ConfigureAwait(false);
    }

    internal async Task CloseRelaySessionAsync(Guid sessionId, string reason)
    {
        if (_sessions.TryRemove(sessionId, out var transport))
        {
            transport.CompleteLocally();
            try
            {
                await SendJsonAsync(new SignalMessage
                {
                    Type = SignalTypes.CloseSession,
                    SessionId = sessionId.ToString("N"),
                    Reason = reason,
                }, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Best effort: the server also cleans up sessions when the WebSocket closes.
            }
        }
    }

    private async Task SendJsonAsync(SignalMessage message, CancellationToken cancellationToken)
    {
        var json = SignalMessageSerializer.Serialize(message);
        await SendRawAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, cancellationToken).ConfigureAwait(false);
    }

    private async Task SendRawAsync(byte[] data, WebSocketMessageType messageType, CancellationToken cancellationToken)
    {
        if (_socket.State != WebSocketState.Open)
        {
            throw new RelayException("connection_closed", "The relay connection is closed.");
        }

        try
        {
            await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_socket.State != WebSocketState.Open)
                {
                    throw new RelayException("connection_closed", "The relay connection is closed.");
                }

                await _socket.SendAsync(data.AsMemory(), messageType, endOfMessage: true, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }
        }
        catch (WebSocketException ex)
        {
            throw new RelayException("connection_closed", $"Relay connection failed: {ex.Message}");
        }
        catch (ObjectDisposedException ex)
        {
            throw new RelayException("connection_closed", $"Relay connection is closed: {ex.Message}");
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var reason = "connection_closed";
        try
        {
            var buffer = new byte[ReceiveBufferSize];
            while (!_cts.IsCancellationRequested)
            {
                using var stream = new MemoryStream();
                WebSocketMessageType? messageType = null;
                var tooBig = false;

                while (true)
                {
                    var result = await _socket.ReceiveAsync(buffer.AsMemory(), _cts.Token).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        reason = string.IsNullOrWhiteSpace(_socket.CloseStatusDescription) ? "closed_by_server" : _socket.CloseStatusDescription!;
                        return;
                    }

                    if (messageType is not null && result.MessageType != messageType)
                    {
                        reason = "protocol_error";
                        return;
                    }

                    messageType ??= result.MessageType;
                    if (stream.Length + result.Count > MaxMessageBytes)
                    {
                        tooBig = true;
                        break;
                    }

                    if (result.Count > 0)
                    {
                        stream.Write(buffer, 0, result.Count);
                    }

                    if (result.EndOfMessage)
                    {
                        break;
                    }
                }

                if (tooBig)
                {
                    reason = "message_too_large";
                    return;
                }

                if (messageType == WebSocketMessageType.Text)
                {
                    DispatchText(Encoding.UTF8.GetString(stream.GetBuffer(), 0, checked((int)stream.Length)));
                }
                else
                {
                    var frame = stream.GetBuffer().AsSpan(0, checked((int)stream.Length));
                    if (RelayFraming.TryUnwrap(frame, out var sessionId, out var payload) && _sessions.TryGetValue(sessionId, out var transport))
                    {
                        transport.EnqueueBinary(payload.ToArray());
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Disposed.
        }
        catch (WebSocketException ex)
        {
            reason = ex.WebSocketErrorCode.ToString();
        }
        catch (Exception)
        {
            reason = "connection_error";
        }
        finally
        {
            CompleteAll(reason);
        }
    }

    private void DispatchText(string json)
    {
        var message = SignalMessageSerializer.TryDeserialize(json);
        if (message is null)
        {
            return;
        }

        switch (message.Type)
        {
            case SignalTypes.Registered:
            case SignalTypes.RegisterFailed:
                _registerCompletion?.TrySetResult(message);
                break;

            case SignalTypes.SessionCreated:
                _connectCompletion?.TrySetResult((message, null));
                break;

            case SignalTypes.ConnectFailed:
                _connectCompletion?.TrySetResult((null, message));
                break;

            case SignalTypes.Incoming:
                HandleIncoming(message);
                break;

            case SignalTypes.Relay:
                HandleRelayText(message);
                break;

            case SignalTypes.PeerLeft:
                if (Guid.TryParse(message.SessionId, out var leftId) && _sessions.TryRemove(leftId, out var leftTransport))
                {
                    leftTransport.CompleteFromPeer();
                }

                break;
        }
    }

    private void HandleIncoming(SignalMessage message)
    {
        if (_role != RelayClientRole.Host || !Guid.TryParse(message.SessionId, out var sessionId))
        {
            return;
        }

        var transport = new RelaySessionTransport(
            this,
            sessionId,
            isHostSide: true,
            controllerName: SanitizePeerName(message.ControllerName),
            hostName: _name,
            supportsP2P: message.P2P == true,
            udpReflectorPort: message.UdpPort);
        if (!_sessions.TryAdd(sessionId, transport))
        {
            return;
        }

        var handler = SessionOpened;
        if (handler is null)
        {
            _ = CloseRelaySessionAsync(sessionId, "no_handler");
            return;
        }

        try
        {
            handler(transport);
        }
        catch
        {
            _ = CloseRelaySessionAsync(sessionId, "handler_error");
        }
    }

    private static string SanitizePeerName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "Controller";
        }

        var builder = new StringBuilder(Math.Min(name.Length, 64));
        foreach (var ch in name)
        {
            if (char.IsControl(ch) || ch is '\u061C' or '\u200E' or '\u200F' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069'))
            {
                continue;
            }

            builder.Append(ch);
            if (builder.Length >= 64)
            {
                break;
            }
        }

        var trimmed = builder.ToString().Trim();
        return trimmed.Length == 0 ? "Controller" : trimmed;
    }

    private void HandleRelayText(SignalMessage message)
    {
        if (!Guid.TryParse(message.SessionId, out var sessionId) || !_sessions.TryGetValue(sessionId, out var transport))
        {
            return;
        }

        if (string.IsNullOrEmpty(message.Data))
        {
            return;
        }

        byte[] raw;
        try
        {
            raw = Convert.FromBase64String(message.Data);
        }
        catch (FormatException)
        {
            return;
        }

        transport.EnqueueText(Encoding.UTF8.GetString(raw));
    }

    private void CompleteAll(string reason)
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0)
        {
            return;
        }

        _registerCompletion?.TrySetResult(new SignalMessage { Type = SignalTypes.RegisterFailed, Code = "connection_closed", Message = reason });
        _connectCompletion?.TrySetResult((null, new SignalMessage { Type = SignalTypes.ConnectFailed, Code = "connection_closed", Message = reason }));

        foreach (var kvp in _sessions)
        {
            if (_sessions.TryRemove(kvp.Key, out var transport))
            {
                transport.CompleteFromPeer();
            }
        }

        try
        {
            ConnectionClosed?.Invoke(reason);
        }
        catch
        {
            // Listener failures must not break cleanup.
        }
    }

    private void EnsureRole(RelayClientRole expected)
    {
        if (_role != expected)
        {
            throw new InvalidOperationException($"This RelayClient has role {_role}; the requested operation requires {expected}.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cts.Cancel();
        try
        {
            if (_socket.State == WebSocketState.Open)
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", closeCts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // ignored
        }

        CompleteAll("disposed");
        _socket.Dispose();

        if (_receiveLoop is not null)
        {
            try
            {
                await _receiveLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // ignored
            }
        }

        _cts.Dispose();
        _sendLock.Dispose();
    }
}

/// <summary>An <see cref="ITransport"/> for one relayed session, multiplexed over a <see cref="RelayClient"/> WebSocket.</summary>
public sealed class RelaySessionTransport : ITransport
{
    public const int MaxInboundFrames = 2048;

    private readonly RelayClient _client;
    private readonly Channel<TransportFrame> _inbound = Channel.CreateBounded<TransportFrame>(new BoundedChannelOptions(MaxInboundFrames)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.Wait,
        AllowSynchronousContinuations = false,
    });

    private int _closed;

    internal RelaySessionTransport(RelayClient client, Guid sessionId, bool isHostSide, string? controllerName, string? hostName, bool supportsP2P = false, int? udpReflectorPort = null)
    {
        _client = client;
        SessionId = sessionId;
        IsHostSide = isHostSide;
        ControllerName = controllerName;
        HostName = hostName;
        SupportsP2P = supportsP2P;
        UdpReflectorPort = udpReflectorPort;
    }

    public TransportKind Kind => TransportKind.Relay;

    public Guid SessionId { get; }

    public bool IsHostSide { get; }

    public string? ControllerName { get; }

    public string? HostName { get; }

    /// <summary>True when the server signaled that both paired peers support UDP hole punching.</summary>
    public bool SupportsP2P { get; }

    /// <summary>UDP reflection port advertised by the server for P2P; null/0 when unavailable.</summary>
    public int? UdpReflectorPort { get; }

    public Task SendTextAsync(string text, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(IsClosed, this);
        return _client.SendRelayTextAsync(SessionId, text, cancellationToken);
    }

    public Task SendBinaryAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(IsClosed, this);
        return _client.SendRelayBinaryAsync(SessionId, data, cancellationToken);
    }

    public async Task<TransportFrame?> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            while (await _inbound.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (_inbound.Reader.TryRead(out var frame))
                {
                    return frame;
                }
            }

            return null;
        }
        catch (ChannelClosedException)
        {
            return null;
        }
    }

    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    internal void EnqueueText(string text)
    {
        if (!IsClosed && !_inbound.Writer.TryWrite(new TransportFrame.Text(text)))
        {
            CompleteFromPeer();
        }
    }

    internal void EnqueueBinary(byte[] data)
    {
        if (!IsClosed && !_inbound.Writer.TryWrite(new TransportFrame.Binary(data)))
        {
            CompleteFromPeer();
        }
    }

    /// <summary>Marks the transport closed because the peer or relay ended the session. Queued frames remain readable.</summary>
    internal void CompleteFromPeer()
    {
        Interlocked.Exchange(ref _closed, 1);
        _inbound.Writer.TryComplete();
    }

    /// <summary>Marks the transport closed locally and wakes any pending receive.</summary>
    internal void CompleteLocally()
    {
        Interlocked.Exchange(ref _closed, 1);
        _inbound.Writer.TryComplete();
    }

    public Task CloseAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return Task.CompletedTask;
        }

        _inbound.Writer.TryComplete();
        return _client.CloseRelaySessionAsync(SessionId, "closed");
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync().ConfigureAwait(false);
    }
}
