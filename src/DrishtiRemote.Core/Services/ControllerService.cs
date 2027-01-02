using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using DrishtiRemote.Core.Net;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Security;
using DrishtiRemote.Core.Session;
using DrishtiRemote.Core.Storage;
using DrishtiRemote.Core.Transport;

namespace DrishtiRemote.Core.Services;

public enum ConnectionMode
{
    Relay,
    Direct,
}

/// <summary>Parameters for one controller connection attempt.</summary>
public sealed class ControllerConnectRequest
{
    public ConnectionMode Mode { get; init; } = ConnectionMode.Relay;

    /// <summary>9-digit device ID for relay mode, or host / host:port for direct mode.</summary>
    public string Target { get; init; } = string.Empty;

    /// <summary>One-time code or unattended password.</summary>
    public string Secret { get; init; } = string.Empty;

    /// <summary><see cref="ControlTypes.AuthCode"/> or <see cref="ControlTypes.AuthPassword"/>.</summary>
    public string AuthMode { get; init; } = ControlTypes.AuthCode;

    public string ControllerName { get; init; } = "Controller";

    /// <summary>Request a view-only session: remote input, clipboard sync, and file transfer are disabled.</summary>
    public bool ViewOnly { get; init; }

    public string RelayUrl { get; init; } = AppSettings.DefaultRelayUrl;

    /// <summary>Optional HTTP proxy URL for relay WebSocket connections; empty means direct.</summary>
    public string ProxyUrl { get; init; } = string.Empty;
    public int DirectPort { get; init; } = AppSettings.DefaultDirectPort;
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(12);
    public TimeSpan ApprovalTimeout { get; init; } = TimeSpan.FromSeconds(70);

    /// <summary>Attempt direct UDP hole punching when the relay signals both peers and the server support it.</summary>
    public bool EnableP2P { get; init; } = true;
    public TimeSpan P2PTimeout { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Folder where files sent by the host are saved. Defaults to Downloads\DrishtiRemote; tests override it.</summary>
    public string? ReceivedFilesDirectory { get; init; }

    /// <summary>Advertise IMA ADPCM audio support in the handshake so compatible hosts send compressed audio.</summary>
    public bool EnableAudioAdpcm { get; init; } = true;
}

public sealed record ControllerSessionInfo
{
    public string HostName { get; init; } = "Remote PC";
    public string? Platform { get; init; }
    public IReadOnlyList<DisplayInfo> Displays { get; init; } = [];
    public bool ViewOnly { get; init; }
    public bool SupportsClipboard { get; init; } = true;
    public bool SupportsFileTransfer { get; init; }
    public bool SupportsAudio { get; init; }
    public string AudioCodec { get; init; } = AudioAdpcmCodec.CodecPcm;
    public bool SupportsAdpcmAudio => string.Equals(AudioCodec, AudioAdpcmCodec.CodecAdpcm, StringComparison.Ordinal);
    public TransportKind TransportKind { get; init; }
    public ConnectionMode Mode { get; init; }
    public string Target { get; init; } = string.Empty;
    public string AuthMode { get; init; } = ControlTypes.AuthCode;
}

public sealed record ControllerConnectResult
{
    public bool Success { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public ControllerSessionInfo? Info { get; init; }

    public static ControllerConnectResult Fail(string code, string? message = null) =>
        new() { Success = false, ErrorCode = code, ErrorMessage = message ?? ControllerErrors.ToUserMessage(code) };

    public static ControllerConnectResult Ok(ControllerSessionInfo info) =>
        new() { Success = true, Info = info };
}

public static class ControllerErrors
{
    public const string InvalidRequest = "invalid_request";
    public const string ConnectFailed = "connect_failed";
    public const string RelayUnreachable = "relay_unreachable";
    public const string Timeout = "timeout";
    public const string Offline = "offline";
    public const string HostBusy = "host_busy";
    public const string Paused = "relay_paused";
    public const string ProtocolError = HandshakeErrors.ProtocolError;

    public static string ToUserMessage(string? code, string? detail = null) => code switch
    {
        InvalidRequest => detail ?? "Check the remote ID or address and try again.",
        ConnectFailed => detail ?? "Could not reach that device. Make sure Drishti Remote is open on the host and the address/port is correct.",
        RelayUnreachable => detail ?? "Could not reach the relay server. Check the Relay URL in Settings and your internet connection.",
        Timeout => detail ?? "The connection timed out. Check the address and network, then try again.",
        Offline => "That device is offline or does not exist on this relay. Check the 9-digit ID and make sure the host is online.",
        HostBusy => "That device already has the maximum number of active sessions. Try again in a moment.",
        Paused => "The relay server is paused. Try again shortly.",
        ProtocolError => "The remote device sent an unexpected response.",
        _ => detail ?? HandshakeErrors.ToUserMessage(code),
    };
}

/// <summary>
/// One controller-side remote session. Connects over direct TCP or the relay, performs the
/// end-to-end SRP handshake, exchanges session info, then raises frame/control/clipboard events
/// from a background receive loop until the session closes.
/// </summary>
public sealed class ControllerService : IAsyncDisposable
{
    private const int MaxPendingClipboardGroups = 2;
    private const int MaxClipboardGroupsPerWindow = 10;
    private const long ClipboardGroupTtlMs = 60_000;
    private const long ClipboardGroupRateWindowMs = 60_000;
    private static readonly TimeSpan HostFileOfferTimeout = TimeSpan.FromSeconds(60);

    private readonly CancellationTokenSource _cts = new();
    private readonly object _transferGate = new();
    private readonly Dictionary<Guid, PendingFileTransfer> _pendingTransfers = new();
    private PendingFileTransfer? _activeOutgoingFile;
    private readonly object _hostFileGate = new();
    private readonly object _hostFileEventLock = new();
    private readonly object _hostClipboardGroupsLock = new();
    private readonly Dictionary<string, ClipboardFileBatch> _hostClipboardGroups = new();
    private readonly Queue<long> _hostClipboardGroupTimestamps = new();
    private string _receivedFilesDirectory = FileTransferRules.GetDefaultReceiveDirectory();
    private HostFileOffer? _pendingHostOffer;
    private IncomingHostFile? _incomingHostFile;
    private SecureSession? _session;
    private RelayClient? _relayClient;
    private Task? _pump;
    private int _closedRaised;
    private int _disconnecting;

    /// <summary>Raised on the receive loop for each decoded video frame.</summary>
    public event Action<VideoFramePacket>? VideoFrameReceived;

    /// <summary>Raised on the receive loop when the host sends updated display geometry.</summary>
    public event Action<IReadOnlyList<DisplayInfo>>? DisplaysChanged;

    /// <summary>Raised on the receive loop for pong, notice, error, and other host control messages.</summary>
    public event Action<ControlMessage>? ControlReceived;

    /// <summary>Raised on the receive loop when the host clipboard text arrives.</summary>
    public event Action<string>? ClipboardReceived;

    /// <summary>Raised on the receive loop when the host clipboard image (PNG bytes) arrives.</summary>
    public event Action<byte[]>? ClipboardImageReceived;

    /// <summary>Raised once all files of a host clipboard copy batch have been saved locally.</summary>
    public event Action<IReadOnlyList<string>>? ClipboardFilesReceived;

    /// <summary>Raised on the receive loop when the host shares a chunk of system audio PCM.</summary>
    public event Action<byte[]>? AudioReceived;

    /// <summary>Raised on the receive loop when the host offers a file; the subscriber accepts or declines the offer.</summary>
    public event Action<HostFileOffer>? HostFileOffered;

    /// <summary>Raised on the receive loop while an accepted host file is being written locally.</summary>
    public event Action<FileTransferProgress>? HostFileProgress;

    /// <summary>Raised once an accepted host file finishes, fails, or is canceled.</summary>
    public event Action<FileTransferResult>? HostFileCompleted;

    /// <summary>Raised on the receive loop when the host sends a chat message.</summary>
    public event Action<ChatMessage>? ChatMessageReceived;

    /// <summary>Raised exactly once when the session ends (reason: disconnected, host_closed, connection_lost, security_error, disposed).</summary>
    public event Action<string>? Closed;

    /// <summary>Raised when the underlying transport changes mid-session (e.g. P2P UDP falling back to relay).</summary>
    public event Action<TransportKind>? TransportChanged;

    public ControllerSessionInfo? Info { get; private set; }

    public bool IsViewOnly => Info?.ViewOnly == true;

    public bool IsConnected => _session is not null && !_session.IsClosed && Volatile.Read(ref _closedRaised) == 0;

    public async Task<ControllerConnectResult> ConnectAsync(ControllerConnectRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_session is not null)
        {
            throw new InvalidOperationException("This ControllerService is already connected.");
        }

        if (request.AuthMode != ControlTypes.AuthCode && request.AuthMode != ControlTypes.AuthPassword)
        {
            return ControllerConnectResult.Fail(ControllerErrors.InvalidRequest, "Choose either one-time code or password access.");
        }

        if (string.IsNullOrWhiteSpace(request.Secret))
        {
            return ControllerConnectResult.Fail(HandshakeErrors.MissingCredentials);
        }

        if (request.AuthMode == ControlTypes.AuthCode && OneTimeCode.Normalize(request.Secret).Length != OneTimeCode.Length)
        {
            return ControllerConnectResult.Fail(HandshakeErrors.MissingCredentials, "Enter the complete 8-character security code shown on the remote device.");
        }

        var controllerName = string.IsNullOrWhiteSpace(request.ControllerName) ? "Controller" : request.ControllerName.Trim();
        var target = request.Target?.Trim() ?? string.Empty;
        _receivedFilesDirectory = string.IsNullOrWhiteSpace(request.ReceivedFilesDirectory)
            ? FileTransferRules.GetDefaultReceiveDirectory()
            : request.ReceivedFilesDirectory!;
        ITransport? transport = null;
        var connected = false;

        try
        {
            if (request.Mode == ConnectionMode.Direct)
            {
                if (!EndpointParser.TryParseDirectAddress(target, request.DirectPort, out var host, out var port))
                {
                    return ControllerConnectResult.Fail(ControllerErrors.InvalidRequest, "Enter a valid address, for example 192.168.1.20:47821.");
                }

                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                connectCts.CancelAfter(request.ConnectTimeout);
                try
                {
                    transport = await TcpTransport.ConnectAsync(host, port, connectCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return ControllerConnectResult.Fail(ControllerErrors.Timeout, $"Timed out connecting to {host}:{port}. Check the address, port, and that the host is accepting connections.");
                }
                catch (SocketException ex)
                {
                    return ControllerConnectResult.Fail(ControllerErrors.ConnectFailed, $"Could not reach {host}:{port} ({ex.SocketErrorCode}). Make sure Drishti Remote is open on the host and accepting connections.");
                }
                catch (Exception ex) when (ex is ArgumentException or IOException)
                {
                    return ControllerConnectResult.Fail(ControllerErrors.ConnectFailed, $"Could not reach {host}:{port}. {ex.Message}");
                }
            }
            else
            {
                if (!AppSettings.IsValidDeviceId(target))
                {
                    return ControllerConnectResult.Fail(ControllerErrors.InvalidRequest, "Enter the remote device's 9-digit ID.");
                }

                if (!EndpointParser.TryNormalizeRelayUrl(request.RelayUrl, out var relayUrl) || relayUrl is null)
                {
                    return ControllerConnectResult.Fail(ControllerErrors.RelayUnreachable, "The relay URL is invalid. Set ws://host:port or wss://host in Settings.");
                }

                var relay = new RelayClient(relayUrl, RelayClientRole.Controller, proxyUrl: request.ProxyUrl);
                _relayClient = relay;
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                connectCts.CancelAfter(request.ConnectTimeout);
                try
                {
                    await relay.ConnectAsync(connectCts.Token).ConfigureAwait(false);
                    var relayTransport = await relay.OpenSessionAsync(target, controllerName, connectCts.Token, supportsP2P: request.EnableP2P).ConfigureAwait(false);
                    transport = relayTransport;
                    if (request.EnableP2P &&
                        relayTransport.SupportsP2P &&
                        relayTransport.UdpReflectorPort is int udpPort &&
                        udpPort > 0)
                    {
                        var negotiation = await P2PNegotiator.TryUpgradeAsync(
                            relayTransport,
                            isHost: false,
                            relayUrl,
                            udpPort,
                            request.P2PTimeout,
                            cancellationToken).ConfigureAwait(false);
                        if (negotiation.Upgraded && !negotiation.RetainsRelay)
                        {
                            await relayTransport.DisposeAsync().ConfigureAwait(false);
                        }

                        transport = negotiation.Transport;
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    await CleanupAsync().ConfigureAwait(false);
                    return ControllerConnectResult.Fail(ControllerErrors.Timeout, "Timed out contacting the relay server. Check the Relay URL and try again.");
                }
                catch (RelayException ex)
                {
                    await CleanupAsync().ConfigureAwait(false);
                    return ControllerConnectResult.Fail(ex.Code, ControllerErrors.ToUserMessage(ex.Code, ex.Message));
                }
                catch (Exception ex) when (ex is WebSocketException or IOException)
                {
                    await CleanupAsync().ConfigureAwait(false);
                    return ControllerConnectResult.Fail(ControllerErrors.ConnectFailed, $"Could not connect through the relay. {ex.Message}");
                }
            }

            // End-to-end SRP handshake + host approval.
            var handshake = await SessionHandshake.ConnectAsControllerAsync(
                transport,
                request.Secret,
                request.AuthMode,
                controllerName,
                cancellationToken,
                approvalTimeout: request.ApprovalTimeout,
                viewOnly: request.ViewOnly,
                supportsAdpcmAudio: request.EnableAudioAdpcm).ConfigureAwait(false);

            if (!handshake.Success || handshake.Session is null)
            {
                await CleanupAsync().ConfigureAwait(false);
                return ControllerConnectResult.Fail(handshake.ErrorCode ?? ControllerErrors.ConnectFailed, handshake.ErrorMessage);
            }

            var session = handshake.Session;
            _session = session;

            // Announce ourselves and wait for the host's session_info (displays, capabilities).
            try
            {
                using var infoCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
                infoCts.CancelAfter(TimeSpan.FromSeconds(12));
                await session.SendControlAsync(new ControlMessage
                {
                    Type = ControlTypes.Hello,
                    Name = controllerName,
                    Version = "0.1.0",
                    Platform = OperatingSystem.IsLinux() ? "linux" : "windows",
                }, infoCts.Token).ConfigureAwait(false);

                ControlMessage? sessionInfo = null;
                List<VideoFramePacket>? earlyFrames = null;
                while (sessionInfo is null)
                {
                    var packet = await session.ReceiveAsync(infoCts.Token).ConfigureAwait(false);
                    if (packet is null)
                    {
                        await CleanupAsync().ConfigureAwait(false);
                        return ControllerConnectResult.Fail(HandshakeErrors.ConnectionClosed);
                    }

                    if (packet is SessionPacket.Control { Message.Type: ControlTypes.SessionInfo } control)
                    {
                        sessionInfo = control.Message;
                    }
                    else if (packet is SessionPacket.Control { Message.Type: ControlTypes.Error } error)
                    {
                        await CleanupAsync().ConfigureAwait(false);
                        return ControllerConnectResult.Fail(ErrorCodeFromHost(error.Message), error.Message.Message);
                    }
                    else if (packet is SessionPacket.Video earlyVideo)
                    {
                        // Keep any frame that raced ahead of session_info instead of dropping it.
                        (earlyFrames ??= []).Add(earlyVideo.Frame);
                    }
                }

                if (earlyFrames is not null)
                {
                    foreach (var early in earlyFrames)
                    {
                        RaiseVideo(early);
                    }
                }

                var displays = NormalizeDisplays(sessionInfo.Displays);

                var fallbackName = request.Mode == ConnectionMode.Relay ? target : target;
                // Treat view-only as a controller-side safety guarantee too: this keeps input and
                // clipboard blocked even if an older host did not understand the request.
                var viewOnly = request.ViewOnly || handshake.ViewOnly || sessionInfo.ViewOnly == true;
                Info = new ControllerSessionInfo
                {
                    HostName = string.IsNullOrWhiteSpace(sessionInfo.HostName) ? fallbackName : sessionInfo.HostName!,
                    Platform = sessionInfo.Platform,
                    Displays = displays,
                    ViewOnly = viewOnly,
                    SupportsClipboard = !viewOnly && (sessionInfo.SupportsClipboard ?? true),
                    SupportsFileTransfer = !viewOnly && (sessionInfo.SupportsFileTransfer ?? false),
                    SupportsAudio = sessionInfo.SupportsAudio ?? false,
                    AudioCodec = (sessionInfo.SupportsAudio ?? false) &&
                                  string.Equals(sessionInfo.AudioCodec, AudioAdpcmCodec.CodecAdpcm, StringComparison.OrdinalIgnoreCase)
                        ? AudioAdpcmCodec.CodecAdpcm
                        : AudioAdpcmCodec.CodecPcm,
                    TransportKind = transport.Kind,
                    Mode = request.Mode,
                    Target = target,
                    AuthMode = request.AuthMode,
                };
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                await CleanupAsync().ConfigureAwait(false);
                return ControllerConnectResult.Fail(ControllerErrors.Timeout, "Connected, but the remote device did not describe its session in time.");
            }
            catch (CryptographicException)
            {
                await CleanupAsync().ConfigureAwait(false);
                return ControllerConnectResult.Fail(ControllerErrors.ProtocolError, "The session failed its security check. The connection may have been tampered with.");
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
            {
                await CleanupAsync().ConfigureAwait(false);
                return ControllerConnectResult.Fail(HandshakeErrors.ConnectionClosed);
            }

            if (transport is FailoverTransport failoverTransport)
            {
                failoverTransport.SwitchedToFallback += () =>
                {
                    var current = Info;
                    if (current is not null && current.TransportKind != TransportKind.Relay)
                    {
                        Info = current with { TransportKind = TransportKind.Relay };
                        try
                        {
                            TransportChanged?.Invoke(TransportKind.Relay);
                        }
                        catch
                        {
                            // Subscriber failures must not break the session.
                        }
                    }
                };
            }

            _pump = Task.Run(() => PumpAsync(session, _cts.Token), CancellationToken.None);
            connected = true;
            return ControllerConnectResult.Ok(Info);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await CleanupAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            await CleanupAsync().ConfigureAwait(false);
            return ControllerConnectResult.Fail(ControllerErrors.ConnectFailed, ex.Message);
        }
        finally
        {
            if (!connected && transport is not null)
            {
                try
                {
                    await transport.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                    // ignored
                }
            }
        }
    }

    private static string ErrorCodeFromHost(ControlMessage message) =>
        !string.IsNullOrWhiteSpace(message.Reason) ? message.Reason! : ControllerErrors.ProtocolError;

    private static List<DisplayInfo> NormalizeDisplays(IReadOnlyList<DisplayInfo>? raw)
    {
        var displays = raw
            ?.Where(d => d.Width > 0 && d.Height > 0)
            .Select(d => new DisplayInfo
            {
                Index = d.Index,
                Name = d.Name,
                X = d.X,
                Y = d.Y,
                Width = d.Width,
                Height = d.Height,
                Primary = d.Primary,
            })
            .ToList() ?? [];
        if (displays.Count == 0)
        {
            displays.Add(new DisplayInfo { Index = 0, Name = "DISPLAY1", Width = 1920, Height = 1080, Primary = true });
        }

        var ordered = displays
            .OrderByDescending(d => d.Primary)
            .ThenBy(d => d.X)
            .ThenBy(d => d.Y)
            .ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            ordered[i].Index = i;
        }

        return ordered;
    }

    private void HandleSessionInfoUpdate(ControlMessage message)
    {
        var current = Info;
        if (current is null)
        {
            return;
        }

        var displays = NormalizeDisplays(message.Displays);
        Info = current with { Displays = displays };
        try
        {
            DisplaysChanged?.Invoke(displays);
        }
        catch
        {
            // Subscriber failures must not break the receive loop.
        }
    }

    private async Task PumpAsync(SecureSession session, CancellationToken ct)
    {
        var reason = "connection_lost";
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var packet = await session.ReceiveAsync(ct).ConfigureAwait(false);
                if (packet is null)
                {
                    reason = "host_closed";
                    break;
                }

                switch (packet)
                {
                    case SessionPacket.Video video:
                        RaiseVideo(video.Frame);
                        break;

                    case SessionPacket.ClipboardText clipboard:
                        if (!IsViewOnly)
                        {
                            RaiseClipboard(clipboard.Text);
                        }

                        break;

                    case SessionPacket.ClipboardImage clipboardImage:
                        if (!IsViewOnly)
                        {
                            RaiseClipboardImage(clipboardImage.Png);
                        }

                        break;

                    case SessionPacket.Audio audio:
                        if (Info?.SupportsAudio == true)
                        {
                            RaiseAudio(audio.Pcm);
                        }

                        break;

                    case SessionPacket.AudioAdpcm adpcm:
                        if (Info?.SupportsAdpcmAudio == true)
                        {
                            var pcm = AudioAdpcmCodec.DecodeChunk(adpcm.Data);
                            if (pcm is not null)
                            {
                                RaiseAudio(pcm);
                            }
                        }

                        break;

                    case SessionPacket.FileChunk chunk:
                        await HandleHostFileChunkAsync(chunk.Chunk, ct).ConfigureAwait(false);
                        break;

                    case SessionPacket.Control control:
                        if (control.Message.Type == ControlTypes.Disconnect)
                        {
                            reason = string.IsNullOrWhiteSpace(control.Message.Reason) ? "host_closed" : control.Message.Reason!;
                            goto Done;
                        }

                        if (control.Message.Type is ControlTypes.FileAccept or ControlTypes.FileDone or ControlTypes.FileError)
                        {
                            CompletePendingFileControl(control.Message);
                        }
                        else
                        {
                            switch (control.Message.Type)
                            {
                                case ControlTypes.HostFileStart:
                                    if (IsViewOnly)
                                    {
                                        if (Guid.TryParse(control.Message.TransferId, out var rejectedId) && rejectedId != Guid.Empty)
                                        {
                                            _ = RejectHostFileOfferAsync(rejectedId, "File transfer is disabled in view-only sessions.");
                                        }
                                    }
                                    else
                                    {
                                        BeginHostFileOffer(control.Message);
                                    }

                                    break;

                                case ControlTypes.HostFileComplete:
                                    await HandleHostFileCompleteAsync(control.Message, ct).ConfigureAwait(false);
                                    break;

                                case ControlTypes.HostFileCancel:
                                    HandleHostFileCancel(control.Message);
                                    break;

                                case ControlTypes.Chat:
                                    if (ChatRules.TryNormalize(control.Message.ChatText, out var chatText, out _))
                                    {
                                        RaiseChat(new ChatMessage(chatText, DateTimeOffset.UtcNow));
                                    }

                                    break;

                                case ControlTypes.SessionInfo:
                                    HandleSessionInfoUpdate(control.Message);
                                    break;
                            }
                        }

                        RaiseControl(control.Message);
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            reason = "disconnected";
        }
        catch (CryptographicException)
        {
            reason = "security_error";
        }
        catch
        {
            reason = "connection_lost";
        }

    Done:
        Finish(Volatile.Read(ref _disconnecting) != 0 ? "disconnected" : reason);
    }

    /// <summary>Sends an arbitrary encrypted control message. Returns false if the session has ended.</summary>
    public async Task<bool> SendControlAsync(ControlMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var session = _session;
        if (session is null || session.IsClosed || Volatile.Read(ref _closedRaised) != 0)
        {
            return false;
        }

        try
        {
            await session.SendControlAsync(message, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch
        {
            Finish("connection_lost");
            return false;
        }
    }

    public Task<bool> SetStreamAsync(int? quality = null, int? maxFps = null, double? scale = null, bool? paused = null, CancellationToken cancellationToken = default) =>
        SendControlAsync(new ControlMessage
        {
            Type = ControlTypes.SetStream,
            Quality = quality,
            MaxFps = maxFps,
            Scale = scale,
            Paused = paused,
        }, cancellationToken);

    public Task<bool> SelectDisplayAsync(int index, CancellationToken cancellationToken = default) =>
        SendControlAsync(new ControlMessage { Type = ControlTypes.SelectDisplay, Display = index }, cancellationToken);

    public Task<bool> MouseMoveAsync(double nx, double ny, CancellationToken cancellationToken = default) =>
        IsViewOnly
            ? Task.FromResult(false)
            : SendControlAsync(new ControlMessage { Type = ControlTypes.MouseMove, Nx = nx, Ny = ny }, cancellationToken);

    public Task<bool> MouseButtonAsync(string button, bool down, double nx, double ny, CancellationToken cancellationToken = default) =>
        IsViewOnly
            ? Task.FromResult(false)
            : SendControlAsync(new ControlMessage { Type = ControlTypes.MouseButton, Button = button, Down = down, Nx = nx, Ny = ny }, cancellationToken);

    public Task<bool> MouseWheelAsync(int delta, CancellationToken cancellationToken = default) =>
        IsViewOnly
            ? Task.FromResult(false)
            : SendControlAsync(new ControlMessage { Type = ControlTypes.MouseWheel, Delta = delta }, cancellationToken);

    public Task<bool> KeyAsync(int virtualKey, bool down, bool extended = false, CancellationToken cancellationToken = default) =>
        IsViewOnly
            ? Task.FromResult(false)
            : SendControlAsync(new ControlMessage { Type = ControlTypes.Key, Vk = virtualKey, Down = down, Extended = extended }, cancellationToken);

    public Task<bool> TextAsync(string text, CancellationToken cancellationToken = default) =>
        IsViewOnly
            ? Task.FromResult(false)
            : SendControlAsync(new ControlMessage { Type = ControlTypes.Text, Text = text }, cancellationToken);

    public Task<bool> RequestClipboardAsync(CancellationToken cancellationToken = default) =>
        IsViewOnly
            ? Task.FromResult(false)
            : SendControlAsync(new ControlMessage { Type = ControlTypes.ClipboardGet }, cancellationToken);

    public Task<bool> SetClipboardAsync(string text, CancellationToken cancellationToken = default) =>
        IsViewOnly
            ? Task.FromResult(false)
            : SendControlAsync(new ControlMessage { Type = ControlTypes.ClipboardSet, Text = text }, cancellationToken);

    /// <summary>Sends a PNG clipboard image to the host. Disabled in view-only sessions or when the image is invalid/too large.</summary>
    public async Task<bool> SendClipboardImageAsync(byte[] png, CancellationToken cancellationToken = default)
    {
        if (IsViewOnly || !ClipboardRules.IsValidImage(png))
        {
            return false;
        }

        var session = _session;
        if (session is null || session.IsClosed || Volatile.Read(ref _closedRaised) != 0)
        {
            return false;
        }

        try
        {
            await session.SendClipboardImageAsync(png, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch
        {
            Finish("connection_lost");
            return false;
        }
    }

    public Task<bool> PingAsync(int id, CancellationToken cancellationToken = default) =>
        SendControlAsync(new ControlMessage
        {
            Type = ControlTypes.Ping,
            Id = id,
            TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        }, cancellationToken);

    /// <summary>
    /// Sends an encrypted in-session chat message to the host. Chat stays available in view-only
    /// sessions because it does not control the remote machine.
    /// </summary>
    public async Task<ChatSendResult> SendChatAsync(string text, CancellationToken cancellationToken = default)
    {
        if (!ChatRules.TryNormalize(text, out var normalized, out var error))
        {
            return ChatSendResult.Fail(error ?? "Enter a message to send.");
        }

        var session = _session;
        if (session is null || session.IsClosed || Volatile.Read(ref _closedRaised) != 0)
        {
            return ChatSendResult.Fail("The session is not connected.");
        }

        try
        {
            await session.SendControlAsync(new ControlMessage
            {
                Type = ControlTypes.Chat,
                ChatText = normalized,
                TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            }, cancellationToken).ConfigureAwait(false);
            return ChatSendResult.Ok();
        }
        catch (OperationCanceledException)
        {
            return ChatSendResult.Fail("Chat message was canceled.");
        }
        catch
        {
            Finish("connection_lost");
            return ChatSendResult.Fail("The connection to the remote PC was lost.");
        }
    }

    /// <summary>
    /// Sends a local file to the host using encrypted file-chunk packets. The host saves it in its
    /// receive folder (Downloads\DrishtiRemote by default) under a sanitized, collision-free name.
    /// Returns a failed result instead of throwing when the connection drops or the transfer is rejected.
    /// </summary>
    public async Task<FileTransferResult> SendFileAsync(
        string localPath,
        IProgress<FileTransferProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string? clipboardGroup = null,
        bool clipboardLast = false)
    {
        if (IsViewOnly)
        {
            return FileTransferResult.Fail("File transfer is disabled in view-only sessions.");
        }

        if (string.IsNullOrWhiteSpace(localPath))
        {
            return FileTransferResult.Fail("Choose a file to send.");
        }

        string? normalizedGroup = null;
        if (clipboardGroup is not null)
        {
            if (!Guid.TryParse(clipboardGroup, out var parsedGroup) || parsedGroup == Guid.Empty)
            {
                return FileTransferResult.Fail("The clipboard file group is not valid.");
            }

            normalizedGroup = parsedGroup.ToString("D");
        }

        FileInfo fileInfo;
        try
        {
            fileInfo = new FileInfo(localPath);
            if (!fileInfo.Exists)
            {
                return FileTransferResult.Fail("The file no longer exists.");
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return FileTransferResult.Fail("The file path is not valid.");
        }

        var size = fileInfo.Length;
        if (size < 0 || size > FileTransferRules.MaxFileSize)
        {
            return FileTransferResult.Fail("Files larger than 2 GB are not supported.");
        }

        if (normalizedGroup is not null && size > ClipboardRules.MaxFileBytes)
        {
            return FileTransferResult.Fail($"Clipboard sync skips files larger than {ClipboardRules.MaxFileBytes / (1024 * 1024)} MB.");
        }

        if (!IsConnected)
        {
            return FileTransferResult.Fail("The session is not connected.");
        }

        var fileName = fileInfo.Name;
        string resumeKey;
        try
        {
            resumeKey = await FileTransferRules.ComputeResumeKeyAsync(fileInfo.FullName, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return FileTransferResult.Fail("Transfer canceled.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return FileTransferResult.Fail("Could not read the file.");
        }

        try
        {
            fileInfo.Refresh();
            if (!fileInfo.Exists || fileInfo.Length != size)
            {
                return FileTransferResult.Fail("The file changed while starting the transfer.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return FileTransferResult.Fail("Could not read the file.");
        }

        var transferId = Guid.NewGuid();
        var pending = new PendingFileTransfer(transferId);
        lock (_transferGate)
        {
            _pendingTransfers[transferId] = pending;
            _activeOutgoingFile = pending;
        }

        try
        {
            FileStream stream;
            try
            {
                stream = new FileStream(
                    fileInfo.FullName,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    FileTransferRules.ChunkSize,
                    FileOptions.Asynchronous);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return FileTransferResult.Fail("Could not read the file.");
            }

            using (stream)
            {
                if (stream.Length != size)
                {
                    return FileTransferResult.Fail("The file changed while starting the transfer.");
                }

                if (!await SendControlAsync(new ControlMessage
                {
                    Type = ControlTypes.FileStart,
                    TransferId = transferId.ToString("D"),
                    FileName = fileName,
                    FileSize = size,
                    ResumeKey = resumeKey,
                    ClipboardGroup = normalizedGroup,
                    ClipboardLast = normalizedGroup is null ? null : clipboardLast,
                }, cancellationToken).ConfigureAwait(false))
                {
                    return cancellationToken.IsCancellationRequested
                        ? FileTransferResult.Fail("Transfer canceled.")
                        : FileTransferResult.Fail("The connection was lost.");
                }

                using (var acceptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    // Hosts may prompt the user for up to 60 s before accepting an offer.
                    acceptCts.CancelAfter(TimeSpan.FromSeconds(75));
                    bool accepted;
                    try
                    {
                        accepted = await pending.Accepted.Task.WaitAsync(acceptCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        await SendFileCancelBestEffortAsync(transferId).ConfigureAwait(false);
                        return FileTransferResult.Fail("Transfer canceled.");
                    }
                    catch (OperationCanceledException)
                    {
                        await SendFileCancelBestEffortAsync(transferId).ConfigureAwait(false);
                        return FileTransferResult.Fail("The host did not respond to the file offer.");
                    }

                    if (!accepted)
                    {
                        return FileTransferResult.Fail(pending.ErrorMessage ?? "The host rejected the file.");
                    }
                }

                var resumeOffset = pending.ResumeOffset;
                if (resumeOffset < 0 || resumeOffset > size)
                {
                    await SendFileCancelBestEffortAsync(transferId).ConfigureAwait(false);
                    return FileTransferResult.Fail("The remote PC sent an invalid resume position.");
                }

                if (resumeOffset > 0)
                {
                    try
                    {
                        stream.Seek(resumeOffset, SeekOrigin.Begin);
                    }
                    catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException)
                    {
                        await SendFileCancelBestEffortAsync(transferId).ConfigureAwait(false);
                        return FileTransferResult.Fail("Could not read the file.");
                    }
                }

                var resumed = resumeOffset > 0;
                progress?.Report(new FileTransferProgress(fileName, resumeOffset, size) { Resumed = resumed });
                var buffer = new byte[FileTransferRules.ChunkSize];
                long offset = resumeOffset;
                var lastReportMs = Environment.TickCount64;

                while (offset < size)
                {
                    while (pending.IsPaused)
                    {
                        if (pending.ErrorMessage is not null)
                        {
                            return FileTransferResult.Fail(pending.ErrorMessage);
                        }

                        if (cancellationToken.IsCancellationRequested)
                        {
                            await SendFileCancelBestEffortAsync(transferId).ConfigureAwait(false);
                            return FileTransferResult.Fail("Transfer canceled.");
                        }

                        try
                        {
                            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            await SendFileCancelBestEffortAsync(transferId).ConfigureAwait(false);
                            return FileTransferResult.Fail("Transfer canceled.");
                        }
                    }

                    if (pending.ErrorMessage is not null)
                    {
                        return FileTransferResult.Fail(pending.ErrorMessage);
                    }

                    if (cancellationToken.IsCancellationRequested)
                    {
                        await SendFileCancelBestEffortAsync(transferId).ConfigureAwait(false);
                        return FileTransferResult.Fail("Transfer canceled.");
                    }

                    var toRead = (int)Math.Min(buffer.Length, size - offset);
                    int read;
                    try
                    {
                        read = await stream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        await SendFileCancelBestEffortAsync(transferId).ConfigureAwait(false);
                        return FileTransferResult.Fail("Transfer canceled.");
                    }
                    catch (IOException)
                    {
                        await SendFileCancelBestEffortAsync(transferId).ConfigureAwait(false);
                        return FileTransferResult.Fail("Could not read the file.");
                    }

                    if (read <= 0)
                    {
                        await SendFileCancelBestEffortAsync(transferId).ConfigureAwait(false);
                        return FileTransferResult.Fail("The file changed during the transfer.");
                    }

                    var chunk = new FileChunkPacket
                    {
                        TransferId = transferId,
                        Offset = offset,
                        Data = buffer.AsSpan(0, read).ToArray(),
                    };

                    if (!await SendFileChunkAsync(chunk, cancellationToken).ConfigureAwait(false))
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            await SendFileCancelBestEffortAsync(transferId).ConfigureAwait(false);
                            return FileTransferResult.Fail("Transfer canceled.");
                        }

                        return FileTransferResult.Fail("The connection was lost.");
                    }

                    offset += read;
                    var now = Environment.TickCount64;
                    if (offset >= size || now - lastReportMs >= 100)
                    {
                        lastReportMs = now;
                        progress?.Report(new FileTransferProgress(fileName, offset, size) { Resumed = resumed });
                    }
                }

                if (!await SendControlAsync(new ControlMessage
                {
                    Type = ControlTypes.FileComplete,
                    TransferId = transferId.ToString("D"),
                    FileSize = size,
                }, cancellationToken).ConfigureAwait(false))
                {
                    return FileTransferResult.Fail("The connection was lost.");
                }

                using var doneCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                doneCts.CancelAfter(TimeSpan.FromSeconds(30));
                try
                {
                    return await pending.Finished.Task.WaitAsync(doneCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    await SendFileCancelBestEffortAsync(transferId).ConfigureAwait(false);
                    return FileTransferResult.Fail("Transfer canceled.");
                }
                catch (OperationCanceledException)
                {
                    await SendFileCancelBestEffortAsync(transferId).ConfigureAwait(false);
                    return FileTransferResult.Fail("The host did not confirm the transfer.");
                }
            }
        }
        finally
        {
            lock (_transferGate)
            {
                _pendingTransfers.Remove(transferId);
                if (ReferenceEquals(_activeOutgoingFile, pending))
                {
                    _activeOutgoingFile = null;
                }
            }
        }
    }

    /// <summary>
    /// Pauses or resumes the active controller-to-host file send between chunks. Returns false
    /// when no outgoing file transfer is active.
    /// </summary>
    public bool SetFileSendPaused(bool paused)
    {
        lock (_transferGate)
        {
            var pending = _activeOutgoingFile;
            if (pending is null)
            {
                return false;
            }

            pending.IsPaused = paused;
            return true;
        }
    }

    private async Task<bool> SendFileChunkAsync(FileChunkPacket chunk, CancellationToken cancellationToken)
    {
        var session = _session;
        if (session is null || session.IsClosed || Volatile.Read(ref _closedRaised) != 0)
        {
            return false;
        }

        try
        {
            await session.SendFileChunkAsync(chunk, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch
        {
            Finish("connection_lost");
            return false;
        }
    }

    private async Task SendFileCancelBestEffortAsync(Guid transferId)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await SendControlAsync(new ControlMessage
            {
                Type = ControlTypes.FileCancel,
                TransferId = transferId.ToString("D"),
            }, cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best effort.
        }
    }

    private void CompletePendingFileControl(ControlMessage message)
    {
        if (!Guid.TryParse(message.TransferId, out var transferId))
        {
            return;
        }

        PendingFileTransfer? pending;
        lock (_transferGate)
        {
            _pendingTransfers.TryGetValue(transferId, out pending);
        }

        if (pending is null)
        {
            return;
        }

        switch (message.Type)
        {
            case ControlTypes.FileAccept:
                pending.ResumeOffset = Math.Max(0, message.ResumeOffset ?? 0);
                pending.Accepted.TrySetResult(true);
                break;

            case ControlTypes.FileDone:
                pending.Finished.TrySetResult(FileTransferResult.Ok(message.FileName, pending.ResumeOffset > 0));
                break;

            case ControlTypes.FileError:
                pending.Fail(string.IsNullOrWhiteSpace(message.Message)
                    ? "The host could not receive the file."
                    : message.Message!);
                break;
        }
    }

    private void BeginHostFileOffer(ControlMessage message)
    {
        if (!Guid.TryParse(message.TransferId, out var transferId) || transferId == Guid.Empty)
        {
            return;
        }

        if (message.FileSize is not long size || size < 0 || size > FileTransferRules.MaxFileSize)
        {
            _ = RejectHostFileOfferAsync(transferId, "The file size is not supported (maximum 2 GB).");
            return;
        }

        var safeName = FileTransferRules.SanitizeFileName(message.FileName);
        if (safeName.Length == 0)
        {
            _ = RejectHostFileOfferAsync(transferId, "The file name is not valid.");
            return;
        }

        string? resumeKey = null;
        long resumeOffset = 0;
        if (!string.IsNullOrEmpty(message.ResumeKey))
        {
            if (!FileTransferRules.TryValidateResumeKey(message.ResumeKey, out var normalizedKey))
            {
                _ = RejectHostFileOfferAsync(transferId, "The resume key is not valid.");
                return;
            }

            resumeKey = normalizedKey;
            resumeOffset = FileTransferRules.InspectResumableOffset(_receivedFilesDirectory, resumeKey, size);
        }

        string? clipboardGroup = null;
        var clipboardLast = false;
        if (!string.IsNullOrEmpty(message.ClipboardGroup))
        {
            if (!Guid.TryParse(message.ClipboardGroup, out var parsedGroup) || parsedGroup == Guid.Empty)
            {
                _ = RejectHostFileOfferAsync(transferId, "The clipboard file group is not valid.");
                return;
            }

            if (size > ClipboardRules.MaxFileBytes)
            {
                _ = RejectHostFileOfferAsync(
                    transferId,
                    $"Clipboard sync skips files larger than {ClipboardRules.MaxFileBytes / (1024 * 1024)} MB.");
                return;
            }

            clipboardGroup = parsedGroup.ToString("D");
            clipboardLast = message.ClipboardLast ?? false;

            string? groupError = null;
            var nowMs = Environment.TickCount64;
            lock (_hostClipboardGroupsLock)
            {
                PruneHostClipboardGroupsLocked(nowMs);
                if (_hostClipboardGroups.TryGetValue(clipboardGroup, out var batch))
                {
                    if (batch.Paths.Count >= ClipboardRules.MaxFiles)
                    {
                        groupError = $"Clipboard sync supports at most {ClipboardRules.MaxFiles} files at a time.";
                    }
                    else if (batch.TotalBytes + size > ClipboardRules.MaxFilesTotalBytes)
                    {
                        groupError = $"Clipboard sync skips more than {ClipboardRules.MaxFilesTotalBytes / (1024 * 1024)} MB of files at a time.";
                    }
                }
                else if (_hostClipboardGroups.Count >= MaxPendingClipboardGroups)
                {
                    groupError = "Too many clipboard file batches are already in progress.";
                }
                else if (_hostClipboardGroupTimestamps.Count >= MaxClipboardGroupsPerWindow)
                {
                    groupError = "Too many clipboard file batches received. Wait a moment and try again.";
                }
                else
                {
                    _hostClipboardGroupTimestamps.Enqueue(nowMs);
                }
            }

            if (groupError is not null)
            {
                _ = RejectHostFileOfferAsync(transferId, groupError);
                return;
            }
        }

        var offer = new HostFileOffer(
            transferId,
            safeName,
            size,
            DateTimeOffset.UtcNow + HostFileOfferTimeout,
            resumeKey,
            resumeOffset,
            clipboardGroup,
            clipboardLast);
        var busy = false;
        lock (_hostFileGate)
        {
            if (_pendingHostOffer is not null || _incomingHostFile is not null)
            {
                busy = true;
            }
            else
            {
                _pendingHostOffer = offer;
            }
        }

        if (busy)
        {
            _ = RejectHostFileOfferAsync(transferId, "Another file transfer is already in progress.");
            return;
        }

        if (clipboardGroup is not null)
        {
            // Clipboard file batches are accepted automatically (no prompt); limits were checked above.
            offer.Accept();
        }
        else
        {
            var handler = HostFileOffered;
            if (handler is null)
            {
                offer.Decline();
            }
            else
            {
                try
                {
                    handler(offer);
                }
                catch
                {
                    offer.Decline();
                }
            }
        }

        _ = ResolveHostFileOfferAsync(offer);
    }

    private async Task ResolveHostFileOfferAsync(HostFileOffer offer)
    {
        var accepted = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            timeout.CancelAfter(HostFileOfferTimeout);
            try
            {
                accepted = await offer.WaitForDecisionAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                accepted = false;
            }
        }
        catch
        {
            accepted = false;
        }

        if (Volatile.Read(ref _closedRaised) != 0 || _cts.IsCancellationRequested)
        {
            ClearPendingHostOffer(offer);
            return;
        }

        if (!accepted)
        {
            ClearPendingHostOffer(offer);
            await RejectHostFileOfferAsync(
                offer.TransferId,
                offer.IsCompleted ? "The file transfer was declined." : "The file offer timed out.").ConfigureAwait(false);
            return;
        }

        IncomingHostFile? incoming = null;
        try
        {
            if (offer.ResumeKey is not null)
            {
                var (stream, resumeOffset) = FileTransferRules.OpenResumablePartial(_receivedFilesDirectory, offer.ResumeKey, offer.FileSize);
                incoming = new IncomingHostFile
                {
                    Id = offer.TransferId,
                    FileName = offer.FileName,
                    ResumeKey = offer.ResumeKey,
                    PartialPath = FileTransferRules.GetPartialPath(_receivedFilesDirectory, offer.ResumeKey),
                    Size = offer.FileSize,
                    Stream = stream,
                    Received = resumeOffset,
                    WasResumed = resumeOffset > 0,
                    ClipboardGroup = offer.ClipboardGroup,
                    ClipboardLast = offer.ClipboardLast,
                };
            }
            else
            {
                var (stream, savedName, path) = FileTransferRules.CreateUniqueReceiveFile(_receivedFilesDirectory, offer.FileName);
                incoming = new IncomingHostFile
                {
                    Id = offer.TransferId,
                    FileName = savedName,
                    Path = path,
                    Size = offer.FileSize,
                    Stream = stream,
                    ClipboardGroup = offer.ClipboardGroup,
                    ClipboardLast = offer.ClipboardLast,
                };
            }
        }
        catch
        {
            incoming = null;
        }

        if (incoming is null)
        {
            ClearPendingHostOffer(offer);
            await SendControlAsync(new ControlMessage
            {
                Type = ControlTypes.HostFileError,
                TransferId = offer.TransferId.ToString("D"),
                Message = "This PC could not save the file.",
            }, _cts.Token).ConfigureAwait(false);
            return;
        }

        var registered = false;
        lock (_hostFileGate)
        {
            if (Volatile.Read(ref _closedRaised) == 0 && ReferenceEquals(_pendingHostOffer, offer))
            {
                _pendingHostOffer = null;
                _incomingHostFile = incoming;
                registered = true;
            }
        }

        if (!registered)
        {
            incoming.AbortAndDelete();
            return;
        }

        lock (_hostFileGate)
        {
            if (!ReferenceEquals(_incomingHostFile, incoming))
            {
                // A host_file_cancel won the race after the offer was accepted.
                return;
            }
        }

        if (!await SendControlAsync(new ControlMessage
        {
            Type = ControlTypes.HostFileAccept,
            TransferId = offer.TransferId.ToString("D"),
            FileName = incoming.FileName,
            ResumeOffset = incoming.Received,
        }, _cts.Token).ConfigureAwait(false))
        {
            FailIncomingHostFile(incoming, "The connection was lost.");
            return;
        }

        if (Volatile.Read(ref _closedRaised) == 0 && incoming.ClipboardGroup is null)
        {
            RaiseHostFileProgressIfActive(incoming, new FileTransferProgress(incoming.FileName, incoming.Received, incoming.Size)
            {
                Resumed = incoming.WasResumed,
            });
        }
    }

    private async Task HandleHostFileChunkAsync(FileChunkPacket chunk, CancellationToken ct)
    {
        IncomingHostFile? incoming;
        lock (_hostFileGate)
        {
            incoming = _incomingHostFile;
        }

        if (incoming is null || incoming.Id != chunk.TransferId)
        {
            // Unknown or already-canceled transfer: ignore stray chunks.
            return;
        }

        if (chunk.Offset != incoming.Received)
        {
            await FailIncomingHostFileAsync(incoming, "The file data arrived out of order.", ct).ConfigureAwait(false);
            return;
        }

        if (incoming.Received + chunk.Data.Length > incoming.Size)
        {
            await FailIncomingHostFileAsync(incoming, "The file was larger than announced.", ct).ConfigureAwait(false);
            return;
        }

        try
        {
            await incoming.Stream.WriteAsync(chunk.Data, ct).ConfigureAwait(false);
            incoming.Received += chunk.Data.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            await FailIncomingHostFileAsync(incoming, "This PC could not save the file.", ct).ConfigureAwait(false);
            return;
        }

        if (incoming.ClipboardGroup is null)
        {
            RaiseHostFileProgressIfActive(incoming, new FileTransferProgress(incoming.FileName, incoming.Received, incoming.Size)
            {
                Resumed = incoming.WasResumed,
            });
        }
    }

    private async Task HandleHostFileCompleteAsync(ControlMessage message, CancellationToken ct)
    {
        if (!Guid.TryParse(message.TransferId, out var transferId))
        {
            return;
        }

        IncomingHostFile? incoming;
        lock (_hostFileGate)
        {
            incoming = _incomingHostFile is { } current && current.Id == transferId ? current : null;
            if (incoming is null)
            {
                return;
            }

            _incomingHostFile = null;
        }

        if (incoming.Received != incoming.Size)
        {
            ClearHostClipboardGroup(incoming.ClipboardGroup);
            incoming.AbortAndDelete();
            await SendControlAsync(new ControlMessage
            {
                Type = ControlTypes.HostFileError,
                TransferId = transferId.ToString("D"),
                Message = "The file size did not match the announcement.",
            }, ct).ConfigureAwait(false);
            if (incoming.ClipboardGroup is null)
            {
                RaiseHostFileCompleted(FileTransferResult.Fail("The received file was incomplete."));
            }

            return;
        }

        var finalName = incoming.FileName;
        var finalPath = incoming.Path;
        try
        {
            await incoming.Stream.FlushAsync(ct).ConfigureAwait(false);
            await incoming.Stream.DisposeAsync().ConfigureAwait(false);
            if (incoming.ResumeKey is not null)
            {
                var partialPath = incoming.PartialPath ?? FileTransferRules.GetPartialPath(_receivedFilesDirectory, incoming.ResumeKey);
                if (!await FileTransferRules.VerifyResumeKeyAsync(partialPath, incoming.ResumeKey, ct).ConfigureAwait(false))
                {
                    FileTransferRules.DiscardResumablePartial(_receivedFilesDirectory, incoming.ResumeKey);
                    incoming.MarkClosed();
                    ClearHostClipboardGroup(incoming.ClipboardGroup);
                    await SendControlAsync(new ControlMessage
                    {
                        Type = ControlTypes.HostFileError,
                        TransferId = transferId.ToString("D"),
                        Message = "The file contents did not match the resume checksum.",
                    }, ct).ConfigureAwait(false);
                    if (incoming.ClipboardGroup is null)
                    {
                        RaiseHostFileCompleted(FileTransferResult.Fail("The received file did not match its checksum."));
                    }

                    return;
                }

                var (savedName, savedPath) = FileTransferRules.FinalizeResumablePartial(
                    _receivedFilesDirectory,
                    incoming.ResumeKey,
                    incoming.FileName);
                finalName = savedName;
                finalPath = savedPath;
            }

            incoming.MarkClosed();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            ClearHostClipboardGroup(incoming.ClipboardGroup);
            incoming.AbortAndDelete();
            await SendControlAsync(new ControlMessage
            {
                Type = ControlTypes.HostFileError,
                TransferId = transferId.ToString("D"),
                Message = "This PC could not finish writing the file.",
            }, ct).ConfigureAwait(false);
            if (incoming.ClipboardGroup is null)
            {
                RaiseHostFileCompleted(FileTransferResult.Fail("This PC could not finish saving the file."));
            }

            return;
        }

        string[]? clipboardFiles = null;
        if (incoming.ClipboardGroup is not null && !string.IsNullOrEmpty(finalPath))
        {
            lock (_hostClipboardGroupsLock)
            {
                if (!_hostClipboardGroups.TryGetValue(incoming.ClipboardGroup, out var batch))
                {
                    batch = new ClipboardFileBatch();
                    _hostClipboardGroups[incoming.ClipboardGroup] = batch;
                }

                batch.Paths.Add(finalPath!);
                batch.TotalBytes += incoming.Size;
                if (incoming.ClipboardLast)
                {
                    clipboardFiles = batch.Paths.ToArray();
                    _hostClipboardGroups.Remove(incoming.ClipboardGroup);
                }
            }
        }

        await SendControlAsync(new ControlMessage
        {
            Type = ControlTypes.HostFileDone,
            TransferId = transferId.ToString("D"),
            FileName = finalName,
            FileSize = incoming.Size,
        }, ct).ConfigureAwait(false);
        if (incoming.ClipboardGroup is null)
        {
            RaiseHostFileCompleted(FileTransferResult.Ok(finalName, incoming.WasResumed));
        }

        if (clipboardFiles is not null && !IsViewOnly)
        {
            RaiseClipboardFiles(clipboardFiles);
        }
    }

    private void HandleHostFileCancel(ControlMessage message)
    {
        if (!Guid.TryParse(message.TransferId, out var transferId))
        {
            return;
        }

        IncomingHostFile? incoming;
        HostFileOffer? pending = null;
        lock (_hostFileGate)
        {
            incoming = _incomingHostFile is { } current && current.Id == transferId ? current : null;
            if (incoming is not null)
            {
                _incomingHostFile = null;
            }

            if (_pendingHostOffer is { } offer && offer.TransferId == transferId)
            {
                _pendingHostOffer = null;
                pending = offer;
            }
        }

        if (pending is not null)
        {
            pending.Decline();
            if (pending.ClipboardGroup is null)
            {
                RaiseHostFileCompleted(FileTransferResult.Fail("The file transfer was canceled."));
            }
        }

        if (incoming is null)
        {
            return;
        }

        ClearHostClipboardGroup(incoming.ClipboardGroup);
        incoming.CancelAndPreserve();
        if (incoming.ClipboardGroup is null)
        {
            RaiseHostFileCompleted(FileTransferResult.Fail("The file transfer was canceled."));
        }
    }

    private async Task FailIncomingHostFileAsync(IncomingHostFile incoming, string error, CancellationToken ct)
    {
        if (RemoveIncomingHostFile(incoming))
        {
            await SendControlAsync(new ControlMessage
            {
                Type = ControlTypes.HostFileError,
                TransferId = incoming.Id.ToString("D"),
                Message = error,
            }, ct).ConfigureAwait(false);
            if (incoming.ClipboardGroup is null)
            {
                RaiseHostFileCompleted(FileTransferResult.Fail(error));
            }
        }
    }

    private void FailIncomingHostFile(IncomingHostFile incoming, string error)
    {
        if (RemoveIncomingHostFile(incoming) && incoming.ClipboardGroup is null)
        {
            RaiseHostFileCompleted(FileTransferResult.Fail(error));
        }
    }

    private bool RemoveIncomingHostFile(IncomingHostFile incoming)
    {
        bool removed;
        lock (_hostFileGate)
        {
            removed = ReferenceEquals(_incomingHostFile, incoming);
            if (removed)
            {
                _incomingHostFile = null;
            }
        }

        incoming.AbortAndDelete();
        ClearHostClipboardGroup(incoming.ClipboardGroup);
        return removed;
    }

    private void ClearPendingHostOffer(HostFileOffer offer)
    {
        lock (_hostFileGate)
        {
            if (ReferenceEquals(_pendingHostOffer, offer))
            {
                _pendingHostOffer = null;
            }
        }
    }

    private void AbortHostFileTransfers(string error)
    {
        HostFileOffer? offer;
        IncomingHostFile? incoming;
        lock (_hostFileGate)
        {
            offer = _pendingHostOffer;
            _pendingHostOffer = null;
            incoming = _incomingHostFile;
            _incomingHostFile = null;
        }

        offer?.Decline();
        if (incoming is not null)
        {
            ClearHostClipboardGroup(incoming.ClipboardGroup);
            incoming.CancelAndPreserve();
            if (incoming.ClipboardGroup is null)
            {
                RaiseHostFileCompleted(FileTransferResult.Fail(error));
            }
        }

        lock (_hostClipboardGroupsLock)
        {
            _hostClipboardGroups.Clear();
            _hostClipboardGroupTimestamps.Clear();
        }
    }

    private void PruneHostClipboardGroupsLocked(long nowMs)
    {
        List<string>? expired = null;
        foreach (var (key, batch) in _hostClipboardGroups)
        {
            if (nowMs - batch.CreatedAtMs > ClipboardGroupTtlMs)
            {
                (expired ??= []).Add(key);
            }
        }

        if (expired is not null)
        {
            foreach (var key in expired)
            {
                _hostClipboardGroups.Remove(key);
            }
        }

        while (_hostClipboardGroupTimestamps.Count > 0 && nowMs - _hostClipboardGroupTimestamps.Peek() > ClipboardGroupRateWindowMs)
        {
            _hostClipboardGroupTimestamps.Dequeue();
        }
    }

    private sealed class ClipboardFileBatch
    {
        public long CreatedAtMs { get; } = Environment.TickCount64;
        public List<string> Paths { get; } = [];
        public long TotalBytes { get; set; }
    }

    private void ClearHostClipboardGroup(string? group)
    {
        if (group is null)
        {
            return;
        }

        lock (_hostClipboardGroupsLock)
        {
            _hostClipboardGroups.Remove(group);
        }
    }

    private async Task RejectHostFileOfferAsync(Guid transferId, string reason)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await SendControlAsync(new ControlMessage
            {
                Type = ControlTypes.HostFileReject,
                TransferId = transferId.ToString("D"),
                Message = reason,
            }, cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best effort.
        }
    }

    private void RaiseHostFileProgressIfActive(IncomingHostFile incoming, FileTransferProgress progress)
    {
        lock (_hostFileEventLock)
        {
            lock (_hostFileGate)
            {
                if (!ReferenceEquals(_incomingHostFile, incoming))
                {
                    return;
                }
            }

            RaiseHostFileProgress(progress);
        }
    }

    private void RaiseHostFileProgress(FileTransferProgress progress)
    {
        try
        {
            HostFileProgress?.Invoke(progress);
        }
        catch
        {
            // ignored
        }
    }

    private void RaiseHostFileCompleted(FileTransferResult result)
    {
        lock (_hostFileEventLock)
        {
            try
            {
                HostFileCompleted?.Invoke(result);
            }
            catch
            {
                // ignored
            }
        }
    }

    private sealed class IncomingHostFile
    {
        private bool _closed;

        public required Guid Id { get; init; }
        public required string FileName { get; init; }
        public string? Path { get; init; }
        public string? ResumeKey { get; init; }
        public string? PartialPath { get; init; }
        public required long Size { get; init; }
        public required FileStream Stream { get; init; }
        public long Received { get; set; }
        public bool WasResumed { get; init; }
        public string? ClipboardGroup { get; init; }
        public bool ClipboardLast { get; init; }

        public void MarkClosed() => _closed = true;

        /// <summary>Uses the same cleanup semantics as <see cref="AbortAndDelete"/>.</summary>
        public void AbortAndDelete()
        {
            if (_closed)
            {
                return;
            }

            _closed = true;

            try
            {
                Stream.Dispose();
            }
            catch
            {
                // ignored
            }

            DeleteFile(PartialPath);
            DeleteFile(Path);
        }

        /// <summary>
        /// A canceled or disconnected resumable transfer keeps its staged partial so the same file
        /// can resume later. Non-resumable transfers and empty partials are deleted.
        /// </summary>
        public void CancelAndPreserve()
        {
            if (_closed)
            {
                return;
            }

            _closed = true;

            try
            {
                Stream.Dispose();
            }
            catch
            {
                // ignored
            }

            if (ResumeKey is not null)
            {
                if (Received <= 0)
                {
                    DeleteFile(PartialPath);
                }
            }
            else
            {
                DeleteFile(Path);
            }
        }

        private static void DeleteFile(string? path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // Best effort partial-file cleanup.
            }
        }
    }

    private void FailPendingFileTransfers(string error)
    {
        List<PendingFileTransfer> pending;
        lock (_transferGate)
        {
            pending = _pendingTransfers.Values.ToList();
            _pendingTransfers.Clear();
        }

        foreach (var transfer in pending)
        {
            transfer.Fail(error);
        }
    }

    private sealed class PendingFileTransfer
    {
        private volatile string? _error;

        public PendingFileTransfer(Guid id)
        {
            Id = id;
        }

        public Guid Id { get; }

        public long ResumeOffset { get; set; }

        private volatile bool _paused;

        public bool IsPaused
        {
            get => _paused;
            set => _paused = value;
        }

        public TaskCompletionSource<bool> Accepted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<FileTransferResult> Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string? ErrorMessage => _error;

        public void Fail(string error)
        {
            _error = error;
            Accepted.TrySetResult(false);
            Finished.TrySetResult(FileTransferResult.Fail(error));
        }
    }

    /// <summary>Gracefully disconnects: tells the host and closes the transport.</summary>
    public async Task DisconnectAsync()
    {
        Volatile.Write(ref _disconnecting, 1);
        var session = _session;
        if (session is not null)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await session.CloseAsync("disconnect", cts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Best effort.
            }
        }

        Finish("disconnected");
        await CleanupAsync().ConfigureAwait(false);
    }

    /// <summary>Marks the session closed locally (idempotent) and notifies <see cref="Closed"/>.</summary>
    private void Finish(string reason)
    {
        if (Interlocked.Exchange(ref _closedRaised, 1) != 0)
        {
            return;
        }

        var session = _session;
        if (session is not null)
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

        var relay = Interlocked.Exchange(ref _relayClient, null);
        if (relay is not null)
        {
            _ = relay.DisposeAsync();
        }

        FailPendingFileTransfers("The session ended.");
        AbortHostFileTransfers("The session ended.");

        try
        {
            Closed?.Invoke(reason);
        }
        catch
        {
            // Subscriber failures must not break cleanup.
        }
    }

    private async Task CleanupAsync()
    {
        var session = _session;
        _session = null;
        if (session is not null)
        {
            try
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // ignored
            }
        }

        var relay = Interlocked.Exchange(ref _relayClient, null);
        if (relay is not null)
        {
            try
            {
                await relay.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // ignored
            }
        }
    }

    private void RaiseVideo(VideoFramePacket frame)
    {
        try
        {
            VideoFrameReceived?.Invoke(frame);
        }
        catch
        {
            // ignored
        }
    }

    private void RaiseAudio(byte[] pcm)
    {
        try
        {
            AudioReceived?.Invoke(pcm);
        }
        catch
        {
            // ignored
        }
    }

    private void RaiseControl(ControlMessage message)
    {
        try
        {
            ControlReceived?.Invoke(message);
        }
        catch
        {
            // ignored
        }
    }

    private void RaiseChat(ChatMessage message)
    {
        try
        {
            ChatMessageReceived?.Invoke(message);
        }
        catch
        {
            // ignored
        }
    }

    private void RaiseClipboard(string text)
    {
        if (IsViewOnly)
        {
            return;
        }

        try
        {
            ClipboardReceived?.Invoke(text);
        }
        catch
        {
            // ignored
        }
    }

    private void RaiseClipboardImage(byte[] png)
    {
        if (IsViewOnly)
        {
            return;
        }

        try
        {
            ClipboardImageReceived?.Invoke(png);
        }
        catch
        {
            // ignored
        }
    }

    private void RaiseClipboardFiles(IReadOnlyList<string> paths)
    {
        if (IsViewOnly || paths.Count == 0)
        {
            return;
        }

        try
        {
            ClipboardFilesReceived?.Invoke(paths);
        }
        catch
        {
            // ignored
        }
    }

    public async ValueTask DisposeAsync()
    {
        Finish("disposed");
        try
        {
            _cts.Cancel();
        }
        catch
        {
            // ignored
        }

        var pump = _pump;
        if (pump is not null)
        {
            try
            {
                await pump.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // ignored
            }
        }

        await CleanupAsync().ConfigureAwait(false);
        _cts.Dispose();
    }
}
