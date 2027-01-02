using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using DrishtiRemote.Core.Protocol;

namespace DrishtiRemote.Server;

/// <summary>
/// In-memory rendezvous + relay hub. Hosts register a 9-digit device ID; controllers ask
/// to connect to an ID; the hub pairs them and forwards opaque end-to-end encrypted frames.
/// The server never sees plaintext session content or credentials.
/// </summary>
public sealed class RelayHub
{
    public const int MaxSessionsPerHost = 8;
    public const int MaxOnlineHosts = 10_000;
    public const int MaxTotalSessions = 5_000;
    public const int MaxWebSocketMessageBytes = 16 * 1024 * 1024;
    public const int MaxTextRelayCharacters = 2 * 1024 * 1024;
    public const int MaxPendingConnectsPerMinute = 30;
    public const int MaxConnectsPerIpPerMinute = 60;
    private const int MaxTrackedRateLimitIps = 10_000;
    private const int ReceiveBufferSize = 32 * 1024;
    private static readonly TimeSpan RegistrationTimeout = TimeSpan.FromSeconds(15);

    private readonly ConcurrentDictionary<string, HostConnection> _hosts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, RelaySession> _sessions = new();
    private readonly ConcurrentDictionary<string, IpConnectWindow> _ipConnects = new(StringComparer.Ordinal);
    private readonly ILogger<RelayHub> _logger;
    private int _paused;
    private int _udpReflectorPort;
    private long _lastIpCleanupTick;

    public RelayHub(ILogger<RelayHub> logger)
    {
        _logger = logger;
    }

    public int OnlineHosts => _hosts.Count;

    public int ActiveSessions => _sessions.Count;

    public bool IsHostOnline(string deviceId) => _hosts.ContainsKey(deviceId);

    /// <summary>When paused, new host registrations and controller connect requests are refused; existing sessions keep relaying.</summary>
    public bool IsPaused => Volatile.Read(ref _paused) != 0;

    public void SetPaused(bool paused) => Volatile.Write(ref _paused, paused ? 1 : 0);

    /// <summary>Port of the server's UDP reflection endpoint (0 when P2P hole punching is unavailable).</summary>
    public int UdpReflectorPort
    {
        get => Volatile.Read(ref _udpReflectorPort);
        set => Volatile.Write(ref _udpReflectorPort, value);
    }

    public async Task HandleHostAsync(WebSocket socket, CancellationToken cancellationToken, IPAddress? remoteAddress = null)
    {
        var peer = new PeerConnection(socket, remoteAddress);
        var receiveBuffer = new byte[ReceiveBufferSize];
        HostConnection? host = null;
        try
        {
            InboundMessage first;
            using (var registerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                registerCts.CancelAfter(RegistrationTimeout);
                first = await ReceiveAsync(socket, receiveBuffer, registerCts.Token).ConfigureAwait(false);
            }

            if (first.Closed)
            {
                return;
            }

            if (!first.IsText || first.TooBig || first.Text is null)
            {
                await SendAndCloseAsync(peer, Error(SignalTypes.ErrInvalidMessage, "Expected a register message."), cancellationToken).ConfigureAwait(false);
                return;
            }

            var register = SignalMessageSerializer.TryDeserialize(first.Text);
            if (register is null || register.Type != SignalTypes.Register)
            {
                await SendAndCloseAsync(peer, Error(SignalTypes.ErrInvalidMessage, "Expected a register message."), cancellationToken).ConfigureAwait(false);
                return;
            }

            var deviceId = register.DeviceId?.Trim() ?? string.Empty;
            if (!IsValidDeviceId(deviceId))
            {
                await SendAndCloseAsync(peer, Error(SignalTypes.ErrInvalidRequest, "Device ID must be exactly 9 digits."), cancellationToken).ConfigureAwait(false);
                return;
            }

            if (IsPaused)
            {
                await SendAndCloseAsync(peer, Json(new SignalMessage
                {
                    Type = SignalTypes.RegisterFailed,
                    Code = SignalTypes.ErrRelayPaused,
                    Message = "The relay server is paused. Try again shortly.",
                    DeviceId = deviceId,
                }), cancellationToken).ConfigureAwait(false);
                return;
            }

            if (_hosts.Count >= MaxOnlineHosts)
            {
                await SendAndCloseAsync(peer, Json(new SignalMessage
                {
                    Type = SignalTypes.RegisterFailed,
                    Code = SignalTypes.ErrServerBusy,
                    Message = "The relay server is at capacity. Try again later.",
                    DeviceId = deviceId,
                }), cancellationToken).ConfigureAwait(false);
                return;
            }

            host = new HostConnection(peer, deviceId, Sanitize(register.Name, "Windows PC", 64), Sanitize(register.Platform, "windows", 32), Sanitize(register.Version, "0.0.0", 32), register.SupportsP2P == true);
            if (!_hosts.TryAdd(deviceId, host))
            {
                await SendAndCloseAsync(peer, Json(new SignalMessage
                {
                    Type = SignalTypes.RegisterFailed,
                    Code = SignalTypes.ErrIdTaken,
                    Message = "That device ID is already online. Generate a new ID and try again.",
                    DeviceId = deviceId,
                }), cancellationToken).ConfigureAwait(false);
                host = null;
                return;
            }

            await peer.SendTextAsync(Json(new SignalMessage
            {
                Type = SignalTypes.Registered,
                DeviceId = deviceId,
                ServerName = "Drishti Relay",
                ProtocolVersion = SessionHandshakeVersion,
                UdpPort = UdpReflectorPort > 0 ? UdpReflectorPort : (int?)null,
            })).ConfigureAwait(false);
            _logger.LogInformation("Host {DeviceId} ({Name}) registered from {Remote}", deviceId, host.Name, peer.Remote);

            while (!cancellationToken.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                var inbound = await ReceiveAsync(socket, receiveBuffer, cancellationToken).ConfigureAwait(false);
                if (inbound.Closed)
                {
                    break;
                }

                if (inbound.TooBig)
                {
                    await peer.SendTextAsync(Error(SignalTypes.ErrMessageTooLarge, "Message exceeds the maximum size.")).ConfigureAwait(false);
                    break;
                }

                if (inbound.IsText)
                {
                    await HandleHostTextAsync(host, inbound.Text, cancellationToken).ConfigureAwait(false);
                }
                else if (inbound.Binary is not null)
                {
                    await HandleHostBinaryAsync(host, inbound.Binary, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Client disconnected or server shutting down.
        }
        catch (WebSocketException ex)
        {
            _logger.LogDebug(ex, "Host WebSocket error for {DeviceId}", host?.DeviceId ?? "(unregistered)");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected host connection error for {DeviceId}", host?.DeviceId ?? "(unregistered)");
        }
        finally
        {
            if (host is not null)
            {
                await RemoveHostAsync(host).ConfigureAwait(false);
            }
        }
    }

    public async Task HandleControllerAsync(WebSocket socket, CancellationToken cancellationToken, IPAddress? remoteAddress = null)
    {
        var peer = new PeerConnection(socket, remoteAddress);
        var receiveBuffer = new byte[ReceiveBufferSize];
        var connects = new Queue<DateTime>();
        try
        {
            while (!cancellationToken.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                var inbound = await ReceiveAsync(socket, receiveBuffer, cancellationToken).ConfigureAwait(false);
                if (inbound.Closed)
                {
                    break;
                }

                if (inbound.TooBig)
                {
                    await peer.SendTextAsync(Error(SignalTypes.ErrMessageTooLarge, "Message exceeds the maximum size.")).ConfigureAwait(false);
                    break;
                }

                if (!inbound.IsText)
                {
                    if (inbound.Binary is not null)
                    {
                        await HandleControllerBinaryAsync(peer, inbound.Binary).ConfigureAwait(false);
                    }

                    continue;
                }

                if (inbound.Text is null)
                {
                    continue;
                }

                var message = SignalMessageSerializer.TryDeserialize(inbound.Text);
                if (message is null)
                {
                    await peer.SendTextAsync(Error(SignalTypes.ErrInvalidMessage, "Malformed JSON message.")).ConfigureAwait(false);
                    continue;
                }

                switch (message.Type)
                {
                    case SignalTypes.Connect:
                        await HandleConnectAsync(peer, message, connects).ConfigureAwait(false);
                        break;

                    case SignalTypes.Relay:
                        await HandleControllerRelayTextAsync(peer, message).ConfigureAwait(false);
                        break;

                    case SignalTypes.CloseSession:
                        await HandleCloseSessionAsync(peer, message).ConfigureAwait(false);
                        break;

                    default:
                        await peer.SendTextAsync(Error(SignalTypes.ErrInvalidMessage, $"Unsupported message type '{message.Type}'.")).ConfigureAwait(false);
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Client disconnected or server shutting down.
        }
        catch (WebSocketException ex)
        {
            _logger.LogDebug(ex, "Controller WebSocket error for {Peer}", peer.Id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected controller connection error for {Peer}", peer.Id);
        }
        finally
        {
            foreach (var sessionId in peer.Sessions.Keys.ToArray())
            {
                await CloseSessionAsync(sessionId, "controller_disconnected", peer).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleConnectAsync(PeerConnection controller, SignalMessage message, Queue<DateTime> connects)
    {
        var requestId = Sanitize(message.RequestId, string.Empty, 64);
        var targetId = message.TargetId?.Trim() ?? string.Empty;

        // Simple sliding-window rate limit per controller connection.
        var now = DateTime.UtcNow;
        connects.Enqueue(now);
        while (connects.Count > 0 && now - connects.Peek() > TimeSpan.FromMinutes(1))
        {
            connects.Dequeue();
        }

        if (connects.Count > MaxPendingConnectsPerMinute || !TryConsumeIpConnect(controller.RemoteAddress, now))
        {
            await SendConnectFailedAsync(controller, requestId, SignalTypes.ErrRateLimited, "Too many connection attempts. Wait a minute and try again.").ConfigureAwait(false);
            return;
        }

        if (!IsValidDeviceId(targetId))
        {
            await SendConnectFailedAsync(controller, requestId, SignalTypes.ErrInvalidRequest, "Remote ID must be exactly 9 digits.").ConfigureAwait(false);
            return;
        }

        if (IsPaused)
        {
            await SendConnectFailedAsync(controller, requestId, SignalTypes.ErrRelayPaused, "The relay server is paused. Try again shortly.").ConfigureAwait(false);
            return;
        }

        if (_sessions.Count >= MaxTotalSessions)
        {
            await SendConnectFailedAsync(controller, requestId, SignalTypes.ErrServerBusy, "The relay server is at capacity. Try again shortly.").ConfigureAwait(false);
            return;
        }

        if (!_hosts.TryGetValue(targetId, out var host))
        {
            await SendConnectFailedAsync(controller, requestId, SignalTypes.ErrOffline, "That device is offline or does not exist on this relay.").ConfigureAwait(false);
            return;
        }

        var session = new RelaySession(Guid.NewGuid(), host, controller, targetId, Sanitize(message.ControllerName, "Controller", 64));
        var reserved = false;
        lock (host.SessionGate)
        {
            if (host.Sessions.Count < MaxSessionsPerHost)
            {
                host.Sessions[session.Id] = 0;
                reserved = true;
            }
        }

        if (!reserved)
        {
            await SendConnectFailedAsync(controller, requestId, SignalTypes.ErrHostBusy, "The remote device already has the maximum number of active sessions.").ConfigureAwait(false);
            return;
        }

        if (!_sessions.TryAdd(session.Id, session))
        {
            lock (host.SessionGate)
            {
                host.Sessions.TryRemove(session.Id, out _);
            }

            await SendConnectFailedAsync(controller, requestId, SignalTypes.ErrServerBusy, "Could not allocate a session. Try again.").ConfigureAwait(false);
            return;
        }

        controller.Sessions[session.Id] = 0;

        var udpPort = UdpReflectorPort > 0 ? UdpReflectorPort : (int?)null;
        var p2p = udpPort is not null && host.SupportsP2P && message.SupportsP2P == true;

        var notified = await host.Peer.SendTextAsync(Json(new SignalMessage
        {
            Type = SignalTypes.Incoming,
            SessionId = session.Id.ToString("N"),
            ControllerName = session.ControllerName,
            P2P = p2p,
            UdpPort = udpPort,
        })).ConfigureAwait(false);

        if (!notified)
        {
            lock (host.SessionGate)
            {
                host.Sessions.TryRemove(session.Id, out _);
            }

            controller.Sessions.TryRemove(session.Id, out _);
            _sessions.TryRemove(session.Id, out _);
            await SendConnectFailedAsync(controller, requestId, SignalTypes.ErrHostUnreachable, "The remote device could not be reached.").ConfigureAwait(false);
            return;
        }

        await controller.SendTextAsync(Json(new SignalMessage
        {
            Type = SignalTypes.SessionCreated,
            RequestId = requestId,
            SessionId = session.Id.ToString("N"),
            HostName = host.Name,
            P2P = p2p,
            UdpPort = udpPort,
        })).ConfigureAwait(false);

        _logger.LogInformation("Session {SessionId} created: controller {Controller} -> host {DeviceId}", session.Id.ToString("N"), controller.Id, targetId);
    }

    private async Task HandleHostTextAsync(HostConnection host, string? text, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var message = SignalMessageSerializer.TryDeserialize(text);
        if (message is null)
        {
            await host.Peer.SendTextAsync(Error(SignalTypes.ErrInvalidMessage, "Malformed JSON message"), cancellationToken).ConfigureAwait(false);
            return;
        }

        switch (message.Type)
        {
            case SignalTypes.Relay:
                await HandleHostRelayTextAsync(host, message).ConfigureAwait(false);
                break;

            case SignalTypes.CloseSession:
                if (TryGetOwnedSession(message.SessionId, host.Peer, host.Sessions, out var sid))
                {
                    await CloseSessionAsync(sid, Sanitize(message.Reason, "host_closed", 64), host.Peer).ConfigureAwait(false);
                }

                break;

            default:
                await host.Peer.SendTextAsync(Error(SignalTypes.ErrInvalidMessage, $"Unsupported message type '{message.Type}'."), cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    private async Task HandleHostRelayTextAsync(HostConnection host, SignalMessage message)
    {
        if (!TryGetOwnedSession(message.SessionId, host.Peer, host.Sessions, out var sid) || !_sessions.TryGetValue(sid, out var session))
        {
            await host.Peer.SendTextAsync(Error(SignalTypes.ErrSessionNotFound, "Unknown or unauthorized session.")).ConfigureAwait(false);
            return;
        }

        if (message.Data is null || message.Data.Length > MaxTextRelayCharacters)
        {
            await host.Peer.SendTextAsync(Error(SignalTypes.ErrMessageTooLarge, "Relay payload is too large.")).ConfigureAwait(false);
            return;
        }

        await session.Controller.SendTextAsync(Json(new SignalMessage
        {
            Type = SignalTypes.Relay,
            SessionId = sid.ToString("N"),
            From = SignalTypes.FromHost,
            Data = message.Data,
        })).ConfigureAwait(false);
    }

    private async Task HandleControllerRelayTextAsync(PeerConnection controller, SignalMessage message)
    {
        if (!TryGetOwnedSession(message.SessionId, controller, controller.Sessions, out var sid) || !_sessions.TryGetValue(sid, out var session))
        {
            await controller.SendTextAsync(Error(SignalTypes.ErrForbidden, "Unknown or unauthorized session.")).ConfigureAwait(false);
            return;
        }

        if (message.Data is null || message.Data.Length > MaxTextRelayCharacters)
        {
            await controller.SendTextAsync(Error(SignalTypes.ErrMessageTooLarge, "Relay payload is too large.")).ConfigureAwait(false);
            return;
        }

        await session.Host.Peer.SendTextAsync(Json(new SignalMessage
        {
            Type = SignalTypes.Relay,
            SessionId = sid.ToString("N"),
            From = SignalTypes.FromController,
            Data = message.Data,
        })).ConfigureAwait(false);
    }

    private async Task HandleHostBinaryAsync(HostConnection host, byte[] frame, CancellationToken cancellationToken)
    {
        if (!RelayFraming.TryUnwrap(frame, out var sid, out _))
        {
            return;
        }

        if (!host.Sessions.ContainsKey(sid) || !_sessions.TryGetValue(sid, out var session))
        {
            return;
        }

        // Forward the complete [sessionId][ciphertext] frame unchanged; the controller's RelayClient routes it by sessionId.
        await session.Controller.SendBinaryAsync(frame).ConfigureAwait(false);
    }

    private async Task HandleControllerBinaryAsync(PeerConnection controller, byte[] frame)
    {
        if (!RelayFraming.TryUnwrap(frame, out var sid, out _))
        {
            return;
        }

        if (!controller.Sessions.ContainsKey(sid) || !_sessions.TryGetValue(sid, out var session))
        {
            return;
        }

        await session.Host.Peer.SendBinaryAsync(frame).ConfigureAwait(false);
    }

    private async Task HandleCloseSessionAsync(PeerConnection peer, SignalMessage message)
    {
        if (TryGetOwnedSession(message.SessionId, peer, peer.Sessions, out var sid))
        {
            await CloseSessionAsync(sid, Sanitize(message.Reason, "closed_by_peer", 64), peer).ConfigureAwait(false);
        }
        else
        {
            await peer.SendTextAsync(Error(SignalTypes.ErrForbidden, "Unknown or unauthorized session.")).ConfigureAwait(false);
        }
    }

    private static bool TryGetOwnedSession(string? sessionId, PeerConnection peer, ConcurrentDictionary<Guid, byte> owned, out Guid sid)
    {
        sid = Guid.Empty;
        return Guid.TryParse(sessionId, out sid) && owned.ContainsKey(sid);
    }

    private async Task CloseSessionAsync(Guid sessionId, string reason, PeerConnection initiator)
    {
        if (!_sessions.TryRemove(sessionId, out var session))
        {
            initiator.Sessions.TryRemove(sessionId, out _);
            return;
        }

        lock (session.Host.SessionGate)
        {
            session.Host.Sessions.TryRemove(sessionId, out _);
        }

        session.Controller.Sessions.TryRemove(sessionId, out _);

        var other = ReferenceEquals(initiator, session.Host.Peer) ? session.Controller : session.Host.Peer;
        await other.SendTextAsync(Json(new SignalMessage
        {
            Type = SignalTypes.PeerLeft,
            SessionId = sessionId.ToString("N"),
            Reason = reason,
        })).ConfigureAwait(false);
    }

    private async Task RemoveHostAsync(HostConnection host)
    {
        ((System.Collections.Generic.ICollection<KeyValuePair<string, HostConnection>>)_hosts).Remove(new KeyValuePair<string, HostConnection>(host.DeviceId, host));

        Guid[] sessionIds;
        lock (host.SessionGate)
        {
            sessionIds = host.Sessions.Keys.ToArray();
        }

        foreach (var sid in sessionIds)
        {
            await CloseSessionAsync(sid, "host_disconnected", host.Peer).ConfigureAwait(false);
        }

        _logger.LogInformation("Host {DeviceId} unregistered", host.DeviceId);
    }

    private bool TryConsumeIpConnect(IPAddress? remoteAddress, DateTime now)
    {
        if (remoteAddress is null)
        {
            return true;
        }

        if (remoteAddress.IsIPv4MappedToIPv6)
        {
            remoteAddress = remoteAddress.MapToIPv4();
        }

        var nowTick = Environment.TickCount64;
        var lastTick = Volatile.Read(ref _lastIpCleanupTick);
        if (nowTick - lastTick >= 60_000 && Interlocked.CompareExchange(ref _lastIpCleanupTick, nowTick, lastTick) == lastTick)
        {
            var cutoff = now - TimeSpan.FromMinutes(1);
            foreach (var kvp in _ipConnects)
            {
                if (kvp.Value.IsStale(cutoff))
                {
                    _ipConnects.TryRemove(kvp.Key, out _);
                }
            }
        }

        var key = remoteAddress.ToString();
        if (!_ipConnects.ContainsKey(key) && _ipConnects.Count >= MaxTrackedRateLimitIps)
        {
            return false;
        }

        var window = _ipConnects.GetOrAdd(key, static _ => new IpConnectWindow());
        return window.TryConsume(now, MaxConnectsPerIpPerMinute);
    }

    private static Task SendConnectFailedAsync(PeerConnection controller, string requestId, string code, string message) =>
        controller.SendTextAsync(Json(new SignalMessage
        {
            Type = SignalTypes.ConnectFailed,
            RequestId = requestId,
            Code = code,
            Message = message,
        }));

    private static string Json(SignalMessage message) => SignalMessageSerializer.Serialize(message);

    private static string Error(string code, string message) => Json(new SignalMessage { Type = SignalTypes.Error, Code = code, Message = message });

    private static bool IsValidDeviceId(string? deviceId)
    {
        if (deviceId is null || deviceId.Length != 9)
        {
            return false;
        }

        foreach (var ch in deviceId)
        {
            if (ch is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }

    private static string Sanitize(string? value, string fallback, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var builder = new StringBuilder(Math.Min(value.Length, maxLength));
        foreach (var ch in value)
        {
            if (char.IsControl(ch) || IsBidiControl(ch))
            {
                continue;
            }

            builder.Append(ch);
            if (builder.Length >= maxLength)
            {
                break;
            }
        }

        var trimmed = builder.ToString().Trim();
        return trimmed.Length == 0 ? fallback : trimmed;
    }

    private static bool IsBidiControl(char ch) =>
        ch is '\u061C' or '\u200E' or '\u200F'
            or (>= '\u202A' and <= '\u202E')
            or (>= '\u2066' and <= '\u2069');

    private static async Task SendAndCloseAsync(PeerConnection peer, string json, CancellationToken cancellationToken)
    {
        await peer.SendTextAsync(json, cancellationToken).ConfigureAwait(false);
        await peer.CloseOutputAsync("Rejected", cancellationToken).ConfigureAwait(false);
    }

    private static async Task<InboundMessage> ReceiveAsync(WebSocket socket, byte[] buffer, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream();
        WebSocketMessageType? messageType = null;

        while (true)
        {
            ValueWebSocketReceiveResult result;
            try
            {
                result = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
            {
                return InboundMessage.ClosedResult;
            }

            if (result.MessageType == WebSocketMessageType.Close)
            {
                return InboundMessage.ClosedResult;
            }

            if (messageType is not null && result.MessageType != messageType)
            {
                return InboundMessage.ClosedResult;
            }

            messageType ??= result.MessageType;

            if (stream.Length + result.Count > MaxWebSocketMessageBytes)
            {
                return InboundMessage.TooBigResult;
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

        if (messageType == WebSocketMessageType.Text)
        {
            var text = Encoding.UTF8.GetString(stream.GetBuffer(), 0, checked((int)stream.Length));
            return new InboundMessage(false, true, text, null, false);
        }

        return new InboundMessage(false, false, null, stream.ToArray(), false);
    }

    private const int SessionHandshakeVersion = 1;

    private sealed record InboundMessage(bool Closed, bool IsText, string? Text, byte[]? Binary, bool TooBig)
    {
        public static InboundMessage ClosedResult { get; } = new(true, false, null, null, false);
        public static InboundMessage TooBigResult { get; } = new(false, false, null, null, true);
    }

    private sealed class HostConnection
    {
        public HostConnection(PeerConnection peer, string deviceId, string name, string platform, string version, bool supportsP2P)
        {
            Peer = peer;
            DeviceId = deviceId;
            Name = name;
            Platform = platform;
            Version = version;
            SupportsP2P = supportsP2P;
        }

        public PeerConnection Peer { get; }
        public string DeviceId { get; }
        public string Name { get; }
        public string Platform { get; }
        public string Version { get; }
        public bool SupportsP2P { get; }
        public object SessionGate { get; } = new();
        public ConcurrentDictionary<Guid, byte> Sessions { get; } = new();
    }

    private sealed class IpConnectWindow
    {
        private readonly object _lock = new();
        private readonly Queue<DateTime> _timestamps = new();

        public bool TryConsume(DateTime now, int limit)
        {
            lock (_lock)
            {
                _timestamps.Enqueue(now);
                var cutoff = now - TimeSpan.FromMinutes(1);
                while (_timestamps.Count > 0 && _timestamps.Peek() < cutoff)
                {
                    _timestamps.Dequeue();
                }

                return _timestamps.Count <= limit;
            }
        }

        public bool IsStale(DateTime cutoff)
        {
            lock (_lock)
            {
                while (_timestamps.Count > 0 && _timestamps.Peek() < cutoff)
                {
                    _timestamps.Dequeue();
                }

                return _timestamps.Count == 0;
            }
        }
    }

    private sealed record RelaySession(Guid Id, HostConnection Host, PeerConnection Controller, string HostDeviceId, string ControllerName);

    private sealed class PeerConnection
    {
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private readonly WebSocket _socket;

        public PeerConnection(WebSocket socket, IPAddress? remoteAddress)
        {
            _socket = socket;
            RemoteAddress = remoteAddress;
            Id = Guid.NewGuid().ToString("N")[..8];
        }

        public string Id { get; }

        public IPAddress? RemoteAddress { get; }

        public ConcurrentDictionary<Guid, byte> Sessions { get; } = new();

        public string Remote => RemoteAddress?.ToString() ?? "remote";

        public async Task<bool> SendTextAsync(string json, CancellationToken cancellationToken = default)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            return await SendAsync(bytes, WebSocketMessageType.Text, cancellationToken).ConfigureAwait(false);
        }

        public Task<bool> SendBinaryAsync(byte[] data, CancellationToken cancellationToken = default) =>
            SendAsync(data, WebSocketMessageType.Binary, cancellationToken);

        private async Task<bool> SendAsync(byte[] data, WebSocketMessageType messageType, CancellationToken cancellationToken)
        {
            if (_socket.State != WebSocketState.Open)
            {
                return false;
            }

            try
            {
                await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (_socket.State != WebSocketState.Open)
                    {
                        return false;
                    }

                    await _socket.SendAsync(data.AsMemory(), messageType, endOfMessage: true, cancellationToken).ConfigureAwait(false);
                    return true;
                }
                finally
                {
                    _sendLock.Release();
                }
            }
            catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
            {
                return false;
            }
        }

        public async Task CloseOutputAsync(string reason, CancellationToken cancellationToken)
        {
            try
            {
                if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    cts.CancelAfter(TimeSpan.FromSeconds(2));
                    await _socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, reason, cts.Token).ConfigureAwait(false);
                }
            }
            catch
            {
                // ignored
            }
        }
    }
}
