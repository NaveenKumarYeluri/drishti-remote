using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using DrishtiRemote.Core.Net;
using DrishtiRemote.Core.Protocol;

namespace DrishtiRemote.Core.Transport;

/// <summary>
/// Attempts to upgrade a paired relay session to a direct UDP path using relay-mediated candidate
/// exchange and simultaneous UDP hole punching. Runs before the SRP handshake on the relay text
/// channel; either side can abort cleanly and fall back to the relay transport. P2P failures are
/// never fatal to the session.
/// </summary>
internal static class P2PNegotiator
{
    private const string Prefix = "drishti-p2p:";
    private const int ProtocolVersion = 1;
    private const int ProbeIntervalMs = 70;
    private const int AbortConfirmMs = 600;
    private const int SuccessGraceMs = 35;
    private const int MaxCandidates = 8;
    private const int ProbePacketSize = 13;
    private const byte ProbeOpcode = (byte)'P';
    private const byte AckOpcode = (byte)'A';
    private static ReadOnlySpan<byte> ProbeMagic => "DRP1"u8;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static async Task<P2PNegotiationResult> TryUpgradeAsync(
        ITransport relay,
        bool isHost,
        Uri relayUrl,
        int udpReflectorPort,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(relay);
        ArgumentNullException.ThrowIfNull(relayUrl);
        if (udpReflectorPort is < 1 or > 65535)
        {
            return new P2PNegotiationResult(false, relay);
        }

        var totalMs = (int)Math.Clamp(timeout.TotalMilliseconds, 150, 15000);
        var messages = Channel.CreateUnbounded<P2PMessage>();
        var pending = new ConcurrentQueue<TransportFrame>();
        using var relayReaderCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var relayReader = Task.Run(async () =>
        {
            try
            {
                while (!relayReaderCts.IsCancellationRequested)
                {
                    var frame = await relay.ReceiveAsync(relayReaderCts.Token).ConfigureAwait(false);
                    if (frame is null)
                    {
                        break;
                    }

                    if (frame is TransportFrame.Text text && TryParseRelayMessage(text.Value, out var message))
                    {
                        messages.Writer.TryWrite(message);
                    }
                    else
                    {
                        // Preserve application frames consumed during negotiation (for example a handshake
                        // message sent immediately after an abort) so fallback can replay them in order.
                        pending.Enqueue(frame);
                    }
                }
            }
            catch
            {
                // Cancellation or relay closure ends the reader.
            }
            finally
            {
                messages.Writer.TryComplete();
            }
        });

        P2PNegotiationResult result;
        try
        {
            result = await NegotiateCoreAsync(
                relay,
                isHost,
                relayUrl,
                udpReflectorPort,
                totalMs,
                messages.Reader,
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            result = new P2PNegotiationResult(false, relay);
        }

        relayReaderCts.Cancel();
        try
        {
            await relayReader.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        }
        catch
        {
            // ignored
        }

        if (result.Upgraded)
        {
            return result;
        }

        return pending.IsEmpty
            ? new P2PNegotiationResult(false, relay)
            : new P2PNegotiationResult(false, new ReplayTransport(relay, pending));
    }

    private static async Task<P2PNegotiationResult> NegotiateCoreAsync(
        ITransport relay,
        bool isHost,
        Uri relayUrl,
        int udpReflectorPort,
        int totalMs,
        ChannelReader<P2PMessage> messages,
        CancellationToken cancellationToken)
    {
        var deadline = Environment.TickCount64 + totalMs;
        using var userCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = userCts.Token;

        Socket? socket = null;
        IPEndPoint? localEndPoint = null;
        var success = false;
        var peerCommitted = false;

        try
        {
            var reflector = await ResolveReflectorAsync(relayUrl, udpReflectorPort, token).ConfigureAwait(false);
            if (reflector is not null)
            {
                try
                {
                    socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    socket.Bind(new IPEndPoint(IPAddress.Any, 0));
                    localEndPoint = (IPEndPoint)socket.LocalEndPoint!;
                }
                catch
                {
                    socket?.Dispose();
                    socket = null;
                    localEndPoint = null;
                }
            }

            IPEndPoint? publicEndPoint = null;
            if (socket is not null && reflector is not null)
            {
                var reflectBudget = (int)Math.Clamp(totalMs * 0.25, 80, 800);
                publicEndPoint = await ReflectAsync(socket, reflector, reflectBudget, token).ConfigureAwait(false);
            }

            var ownNonce = RandomNumberGenerator.GetBytes(16);
            var ownCandidates = BuildCandidates(publicEndPoint, localEndPoint?.Port ?? 0);
            var ownOffer = new P2PMessage
            {
                Type = "offer",
                Version = ProtocolVersion,
                Nonce = Convert.ToHexString(ownNonce),
                Candidates = ownCandidates,
            };

            if (!await TrySendRelayMessageAsync(relay, Prefix + Serialize(ownOffer), token).ConfigureAwait(false))
            {
                return new P2PNegotiationResult(false, relay);
            }


            // Wait for the peer's offer (or abort) over the relay text channel.
            P2PMessage? peerOffer = null;
            while (Environment.TickCount64 < deadline && !token.IsCancellationRequested)
            {
                while (messages.TryRead(out var message))
                {
                    if (message.Type == "abort")
                    {
                        await TrySendRelayMessageAsync(relay, Prefix + "{\"type\":\"abort\"}", token).ConfigureAwait(false);
                        return new P2PNegotiationResult(false, relay);
                    }

                    if (message.Type == "offer")
                    {
                        peerOffer = message;
                        break;
                    }
                }

                if (peerOffer is not null || messages.Completion.IsCompleted)
                {
                    break;
                }

                await Task.Delay(10, token).ConfigureAwait(false);
            }

            if (peerOffer is null ||
                socket is null ||
                localEndPoint is null ||
                ownCandidates.Count == 0 ||
                !TryParseNonce(ownNonce, out var hostNonce, out var controllerNonce, isHost, peerOffer.Nonce) ||
                !TryParseCandidates(peerOffer.Candidates, out var peerEndpoints) ||
                peerEndpoints.Count == 0)
            {
                await AbortAndConfirmAsync(relay, messages, token).ConfigureAwait(false);
                return new P2PNegotiationResult(false, relay);
            }


            var sessionToken = DeriveToken(hostNonce, controllerNonce);
            var probePacket = BuildProbePacket(ProbeOpcode, sessionToken);
            var ackPacket = BuildProbePacket(AckOpcode, sessionToken);
            IPEndPoint? peerEndPoint = null;
            var localReady = false;
            var sentCommit = false;
            long committedAt = 0;
            var lastProbeAt = 0L;
            var probeBuffer = new byte[512];

            while (Environment.TickCount64 < deadline && !token.IsCancellationRequested)
            {
                var aborted = false;
                while (messages.TryRead(out var message))
                {
                    if (message.Type == "abort")
                    {
                        aborted = true;
                    }
                    else if (message.Type == "commit")
                    {
                        peerCommitted = true;
                    }
                }

                if (aborted)
                {
                    await TrySendRelayMessageAsync(relay, Prefix + "{\"type\":\"abort\"}", token).ConfigureAwait(false);
                    return new P2PNegotiationResult(false, relay);
                }

                if (localReady && !sentCommit)
                {
                    if (!await TrySendRelayMessageAsync(relay, Prefix + "{\"type\":\"commit\"}", token).ConfigureAwait(false))
                    {
                        break;
                    }

                    sentCommit = true;
                }

                if (localReady && sentCommit && peerCommitted)
                {
                    if (committedAt == 0)
                    {
                        committedAt = Environment.TickCount64;
                    }
                    else if (Environment.TickCount64 - committedAt >= SuccessGraceMs)
                    {
                        success = true;
                        break;
                    }
                }

                var now = Environment.TickCount64;
                if (now - lastProbeAt >= ProbeIntervalMs)
                {
                    lastProbeAt = now;
                    foreach (var endpoint in peerEndpoints)
                    {
                        try
                        {
                            await socket.SendToAsync(probePacket, SocketFlags.None, endpoint, token).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException)
                        {
                            if (token.IsCancellationRequested)
                            {
                                break;
                            }
                        }
                    }
                }

                try
                {
                    while (socket.Available > 0)
                    {
                        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                        var received = await socket.ReceiveFromAsync(probeBuffer, SocketFlags.None, remote, token).ConfigureAwait(false);
                        if (received.RemoteEndPoint is not IPEndPoint source)
                        {
                            continue;
                        }

                        if (!TryParseProbePacket(probeBuffer.AsSpan(0, received.ReceivedBytes), sessionToken, out var opcode))
                        {
                            continue;
                        }

                        if (opcode == ProbeOpcode)
                        {
                            try
                            {
                                await socket.SendToAsync(ackPacket, SocketFlags.None, source, token).ConfigureAwait(false);
                            }
                            catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException)
                            {
                                // Peer will keep probing.
                            }
                        }
                        else if (opcode == AckOpcode)
                        {
                            localReady = true;
                            peerEndPoint = source;
                        }
                    }
                }
                catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException)
                {
                    if (token.IsCancellationRequested)
                    {
                        break;
                    }
                }

                try
                {
                    await Task.Delay(10, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            if (success && peerEndPoint is not null)
            {
                var transport = new UdpTransport(socket, peerEndPoint, sessionToken);
                socket = null;
                return new P2PNegotiationResult(true, transport);
            }

            await AbortAndConfirmAsync(relay, messages, token).ConfigureAwait(false);
            return new P2PNegotiationResult(false, relay);
        }
        catch
        {
            return new P2PNegotiationResult(false, relay);
        }
        finally
        {
            socket?.Dispose();
        }
    }

    private static async Task AbortAndConfirmAsync(
        ITransport relay,
        ChannelReader<P2PMessage> messages,
        CancellationToken token)
    {
        await TrySendRelayMessageAsync(relay, Prefix + "{\"type\":\"abort\"}", token).ConfigureAwait(false);

        using var confirmCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        confirmCts.CancelAfter(AbortConfirmMs);
        try
        {
            while (!confirmCts.IsCancellationRequested)
            {
                while (messages.TryRead(out var message))
                {
                    if (message.Type == "abort")
                    {
                        return;
                    }
                }

                if (messages.Completion.IsCompleted)
                {
                    return;
                }

                await Task.Delay(10, confirmCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Peer did not confirm; the relay connection or handshake timeout will resolve it.
        }
    }

    private static async Task<bool> TrySendRelayMessageAsync(ITransport relay, string text, CancellationToken token)
    {
        try
        {
            await relay.SendTextAsync(text, token).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<IPEndPoint?> ResolveReflectorAsync(Uri relayUrl, int udpPort, CancellationToken token)
    {
        try
        {
            if (IPAddress.TryParse(relayUrl.Host, out var literal))
            {
                if (literal.IsIPv4MappedToIPv6)
                {
                    literal = literal.MapToIPv4();
                }

                return literal.AddressFamily == AddressFamily.InterNetwork ? new IPEndPoint(literal, udpPort) : null;
            }

            var addresses = await Dns.GetHostAddressesAsync(relayUrl.Host, token).ConfigureAwait(false);
            var ipv4 = addresses.FirstOrDefault(a =>
            {
                if (a.IsIPv4MappedToIPv6)
                {
                    return true;
                }

                return a.AddressFamily == AddressFamily.InterNetwork;
            });
            if (ipv4 is null)
            {
                return null;
            }

            if (ipv4.IsIPv4MappedToIPv6)
            {
                ipv4 = ipv4.MapToIPv4();
            }

            return new IPEndPoint(ipv4, udpPort);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<IPEndPoint?> ReflectAsync(Socket socket, IPEndPoint reflector, int timeoutMs, CancellationToken token)
    {
        var nonce = RandomNumberGenerator.GetBytes(UdpReflection.NonceSize);
        var request = UdpReflection.BuildRequest(nonce);
        var buffer = new byte[512];
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(timeoutMs);
        var lastSend = 0L;
        try
        {
            while (!cts.IsCancellationRequested)
            {
                var now = Environment.TickCount64;
                if (now - lastSend >= 120)
                {
                    lastSend = now;
                    await socket.SendToAsync(request, SocketFlags.None, reflector, cts.Token).ConfigureAwait(false);
                }

                using var recvCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                recvCts.CancelAfter(40);
                try
                {
                    EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                    var received = await socket.ReceiveFromAsync(buffer, SocketFlags.None, remote, recvCts.Token).ConfigureAwait(false);
                    if (UdpReflection.TryParseResponse(buffer.AsSpan(0, received.ReceivedBytes), nonce, out var observed) && observed is not null)
                    {
                        return observed;
                    }
                }
                catch (OperationCanceledException) when (!cts.IsCancellationRequested)
                {
                    // Send again / keep waiting until the reflection budget expires.
                }
                catch (SocketException)
                {
                    // Transient ICMP errors from a previous send are ignored.
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // Reflection failure simply means no public candidate; local candidates may still work.
        }

        return null;
    }

    private static List<string> BuildCandidates(IPEndPoint? publicEndPoint, int localPort)
    {
        var result = new List<string>();
        void Add(IPAddress? address, int port)
        {
            if (address is null || port is < 1 or > 65535)
            {
                return;
            }

            if (address.IsIPv4MappedToIPv6)
            {
                address = address.MapToIPv4();
            }

            if (address.AddressFamily != AddressFamily.InterNetwork || address.Equals(IPAddress.Any) || address.Equals(IPAddress.Broadcast))
            {
                return;
            }

            var text = $"{address}:{port}";
            if (!result.Contains(text) && result.Count < MaxCandidates)
            {
                result.Add(text);
            }
        }

        if (publicEndPoint is not null)
        {
            Add(publicEndPoint.Address, publicEndPoint.Port);
        }

        if (localPort is > 0 and <= 65535)
        {
            foreach (var local in EndpointParser.GetLocalIPv4Addresses())
            {
                if (IPAddress.TryParse(local, out var address))
                {
                    Add(address, localPort);
                }
            }
        }

        return result;
    }

    private static bool TryParseNonce(byte[] ownNonce, out byte[] hostNonce, out byte[] controllerNonce, bool isHost, string? peerNonceHex)
    {
        hostNonce = [];
        controllerNonce = [];
        if (!TryParseHex16(peerNonceHex, out var peerNonce))
        {
            return false;
        }

        if (isHost)
        {
            hostNonce = ownNonce;
            controllerNonce = peerNonce;
        }
        else
        {
            controllerNonce = ownNonce;
            hostNonce = peerNonce;
        }

        return true;
    }

    private static bool TryParseHex16(string? hex, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(hex) || hex.Length != 32)
        {
            return false;
        }

        try
        {
            bytes = Convert.FromHexString(hex);
            return bytes.Length == 16;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool TryParseCandidates(List<string>? candidates, out List<IPEndPoint> endpoints)
    {
        endpoints = [];
        if (candidates is null)
        {
            return false;
        }

        foreach (var candidate in candidates)
        {
            if (endpoints.Count >= MaxCandidates)
            {
                break;
            }

            if (!IPEndPoint.TryParse(candidate, out var endpoint) || endpoint is null)
            {
                continue;
            }

            if (endpoint.Address.IsIPv4MappedToIPv6)
            {
                endpoint = new IPEndPoint(endpoint.Address.MapToIPv4(), endpoint.Port);
            }

            if (endpoint.AddressFamily != AddressFamily.InterNetwork ||
                endpoint.Port is < 1 or > 65535 ||
                endpoint.Address.Equals(IPAddress.Any) ||
                endpoint.Address.Equals(IPAddress.Broadcast) ||
                endpoints.Contains(endpoint))
            {
                continue;
            }

            endpoints.Add(endpoint);
        }

        return endpoints.Count > 0;
    }

    private static ulong DeriveToken(byte[] hostNonce, byte[] controllerNonce)
    {
        ReadOnlySpan<byte> prefix = "drishti/p2p/v1"u8;
        Span<byte> input = stackalloc byte[prefix.Length + 16 + 16];
        prefix.CopyTo(input);
        hostNonce.CopyTo(input[prefix.Length..]);
        controllerNonce.CopyTo(input[(prefix.Length + 16)..]);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(input, hash);
        return BinaryPrimitives.ReadUInt64BigEndian(hash);
    }

    private static byte[] BuildProbePacket(byte opcode, ulong token)
    {
        var packet = new byte[ProbePacketSize];
        ProbeMagic.CopyTo(packet);
        packet[4] = opcode;
        BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(5, 8), token);
        return packet;
    }

    private static bool TryParseProbePacket(ReadOnlySpan<byte> data, ulong token, out byte opcode)
    {
        opcode = 0;
        if (data.Length != ProbePacketSize ||
            !data[..4].SequenceEqual(ProbeMagic) ||
            BinaryPrimitives.ReadUInt64BigEndian(data.Slice(5, 8)) != token)
        {
            return false;
        }

        opcode = data[4];
        return opcode is ProbeOpcode or AckOpcode;
    }

    private static bool TryParseRelayMessage(string text, out P2PMessage message)
    {
        message = new P2PMessage();
        if (!text.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<P2PMessage>(text.AsSpan(Prefix.Length), JsonOptions);
            if (parsed is null || parsed.Type is not ("offer" or "commit" or "abort"))
            {
                return false;
            }

            message = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string Serialize(P2PMessage message) => JsonSerializer.Serialize(message, JsonOptions);

    private sealed class P2PMessage
    {
        public string? Type { get; set; }
        public int? Version { get; set; }
        public string? Nonce { get; set; }
        public List<string>? Candidates { get; set; }
    }
}

internal sealed record P2PNegotiationResult(bool Upgraded, ITransport Transport);

/// <summary>Replays frames consumed during P2P negotiation back to the session before delegating.</summary>
internal sealed class ReplayTransport : ITransport
{
    private readonly ITransport _inner;
    private readonly ConcurrentQueue<TransportFrame> _pending;

    public ReplayTransport(ITransport inner, ConcurrentQueue<TransportFrame> pending)
    {
        _inner = inner;
        _pending = pending;
    }

    public TransportKind Kind => _inner.Kind;

    public Task SendTextAsync(string text, CancellationToken cancellationToken = default) => _inner.SendTextAsync(text, cancellationToken);

    public Task SendBinaryAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default) => _inner.SendBinaryAsync(data, cancellationToken);

    public async Task<TransportFrame?> ReceiveAsync(CancellationToken cancellationToken = default) =>
        _pending.TryDequeue(out var queued)
            ? queued
            : await _inner.ReceiveAsync(cancellationToken).ConfigureAwait(false);

    public Task CloseAsync() => _inner.CloseAsync();

    public ValueTask DisposeAsync() => _inner.DisposeAsync();
}
