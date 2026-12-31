using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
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
    private const int ProtocolVersion = 3;
    private const int LegacyProtocolVersion = 1;
    private const int ProbeIntervalMs = 70;
    private const int AbortConfirmMs = 600;
    private const int SuccessGraceMs = 35;
    private const int MaxCandidates = 8;
    private const int MaxPeerSocketId = 15;
    private const int SocketsPerFamily = 2;
    private const int LegacyProbePacketSize = 13;
    private const int ProbePacketSize = 15;
    private const byte ProbeOpcode = (byte)'P';
    private const byte AckOpcode = (byte)'A';
    private static ReadOnlySpan<byte> LegacyProbeMagic => "DRP1"u8;
    private static ReadOnlySpan<byte> ProbeMagic => "DRP2"u8;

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
        var fallbackFrames = Channel.CreateUnbounded<TransportFrame>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true,
            AllowSynchronousContinuations = false,
        });
        var negotiationEnded = 0;
        var relayReaderCts = new CancellationTokenSource();
        var relayReaderToken = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, relayReaderCts.Token);
        var relayReader = Task.Run(async () =>
        {
            try
            {
                while (!relayReaderToken.IsCancellationRequested)
                {
                    var frame = await relay.ReceiveAsync(relayReaderToken.Token).ConfigureAwait(false);
                    if (frame is null)
                    {
                        break;
                    }

                    if (frame is TransportFrame.Text text && TryParseRelayMessage(text.Value, out var message))
                    {
                        if (Volatile.Read(ref negotiationEnded) == 0)
                        {
                            messages.Writer.TryWrite(message);
                        }
                    }
                    else
                    {
                        // Preserve application frames consumed while reading negotiation messages so
                        // the fallback transport replays them in order. Keep the single reader alive
                        // until the wrapped fallback transport is closed to avoid racing/canceling a
                        // concurrent socket read and losing an early handshake frame.
                        fallbackFrames.Writer.TryWrite(frame);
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
                fallbackFrames.Writer.TryComplete();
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

        Volatile.Write(ref negotiationEnded, 1);
        if (result.Upgraded)
        {
            if (result.SupportsFailover)
            {
                // Keep the single relay reader alive and hand it to the failover transport so the
                // relayed session can take over without re-running SRP if the UDP path drops.
                var fallback = new PumpedReplayTransport(
                    relay,
                    fallbackFrames.Reader,
                    relayReaderCts,
                    relayReaderToken,
                    relayReader);
                return new P2PNegotiationResult(
                    true,
                    new FailoverTransport(result.Transport, fallback),
                    RetainsRelay: true);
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

            relayReaderCts.Dispose();
            relayReaderToken.Dispose();
            return new P2PNegotiationResult(true, result.Transport);
        }

        return new P2PNegotiationResult(
            false,
            new PumpedReplayTransport(
                relay,
                fallbackFrames.Reader,
                relayReaderCts,
                relayReaderToken,
                relayReader));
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
        var sockets = new List<CandidateSocket>();
        var success = false;

        try
        {
            var reflectors = await ResolveReflectorsAsync(relayUrl, udpReflectorPort, token).ConfigureAwait(false);
            if (reflectors.Count == 0)
            {
                return new P2PNegotiationResult(false, relay);
            }

            // Bind up to two UDP sockets per address family. Multiple ports diversify NAT mappings,
            // and IPv4 + IPv6 sockets are probed in parallel so either family can win.
            var nextSocketId = 0;
            foreach (var family in new[] { AddressFamily.InterNetwork, AddressFamily.InterNetworkV6 })
            {
                var reflector = reflectors.FirstOrDefault(r => r.AddressFamily == family);
                if (reflector is null)
                {
                    continue;
                }

                for (var i = 0; i < SocketsPerFamily; i++)
                {
                    var socket = TryCreateSocket(family);
                    if (socket is null)
                    {
                        break;
                    }

                    sockets.Add(new CandidateSocket(nextSocketId++, socket, family, reflector));
                }
            }

            if (sockets.Count == 0)
            {
                return new P2PNegotiationResult(false, relay);
            }

            var reflectBudget = (int)Math.Clamp(totalMs * 0.25, 80, 800);
            await Task.WhenAll(sockets.Select(async candidate =>
            {
                candidate.PublicEndPoint = await ReflectAsync(candidate.Socket!, candidate.Reflector, reflectBudget, token).ConfigureAwait(false);
            })).ConfigureAwait(false);

            var ownNonce = RandomNumberGenerator.GetBytes(16);
            var ownCandidates = BuildCandidates(sockets);
            var ownOffer = new P2PMessage
            {
                Type = "offer",
                Version = ProtocolVersion,
                Failover = true,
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
                sockets.Count == 0 ||
                ownCandidates.Count == 0 ||
                !TryParseNonce(ownNonce, out var hostNonce, out var controllerNonce, isHost, peerOffer.Nonce) ||
                !TryParseCandidates(peerOffer.Candidates, out var peerEndpoints) ||
                peerEndpoints.Count == 0)
            {
                await AbortAndConfirmAsync(relay, messages, token).ConfigureAwait(false);
                return new P2PNegotiationResult(false, relay);
            }

            var useV2 = (peerOffer.Version ?? LegacyProtocolVersion) >= 2;
            var useFailover = peerOffer.Failover == true;
            List<CandidateSocket> activeSockets;
            if (useV2)
            {
                activeSockets = sockets;
            }
            else
            {
                // Older peers use DRP1 probes and a single socket. Prefer IPv4 for legacy interop.
                var primary = sockets.FirstOrDefault(s => s.Family == AddressFamily.InterNetwork) ?? sockets[0];
                foreach (var candidate in sockets)
                {
                    if (!ReferenceEquals(candidate, primary))
                    {
                        candidate.Dispose();
                    }
                }

                activeSockets = [primary];
            }

            var socketById = activeSockets.ToDictionary(s => s.Id);
            var sessionToken = DeriveToken(hostNonce, controllerNonce);
            var legacyProbePacket = BuildLegacyProbePacket(ProbeOpcode, sessionToken);
            var legacyAckPacket = BuildLegacyProbePacket(AckOpcode, sessionToken);
            var v2ProbePackets = activeSockets.ToDictionary(s => s.Id, s => BuildProbePacket(ProbeOpcode, sessionToken, (ushort)s.Id));
            var v2AckPackets = activeSockets.ToDictionary(s => s.Id, s => BuildProbePacket(AckOpcode, sessionToken, (ushort)s.Id));
            var probeBuffer = new byte[512];

            var localReady = false;
            var legacySentCommit = false;
            var peerCommitted = false;
            int? selectedOwn = null;
            int? selectedPeer = null;
            IPEndPoint? selectedEndpoint = null;
            long committedAt = 0;
            var lastProbeAt = 0L;
            int? sentCommitOwn = null;
            int? sentCommitPeer = null;
            int? peerCommitOwn = null;
            int? peerCommitPeer = null;
            var paths = new Dictionary<(int Own, int Peer), IPEndPoint>();

            bool TrySelectPair(int ownId, int peerId, IPEndPoint endpoint)
            {
                if (!socketById.ContainsKey(ownId) || peerId is < 0 or > MaxPeerSocketId)
                {
                    return false;
                }

                if (selectedOwn != ownId || selectedPeer != peerId)
                {
                    selectedOwn = ownId;
                    selectedPeer = peerId;
                    selectedEndpoint = endpoint;
                    localReady = true;
                    sentCommitOwn = null;
                    sentCommitPeer = null;
                    committedAt = 0;
                }
                else
                {
                    selectedEndpoint = endpoint;
                }

                return true;
            }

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
                        if (!useV2)
                        {
                            peerCommitted = true;
                        }
                        else if (message.Socket is >= 0 and <= MaxPeerSocketId &&
                                 message.PeerSocket is >= 0 and <= MaxPeerSocketId)
                        {
                            peerCommitPeer = message.Socket.Value;
                            peerCommitOwn = message.PeerSocket.Value;
                            peerCommitted = false;
                        }
                    }
                }

                if (aborted)
                {
                    await TrySendRelayMessageAsync(relay, Prefix + "{\"type\":\"abort\"}", token).ConfigureAwait(false);
                    return new P2PNegotiationResult(false, relay);
                }

                if (useV2 && selectedOwn is int currentOwn && selectedPeer is int currentPeer)
                {
                    if (peerCommitOwn == currentOwn && peerCommitPeer == currentPeer)
                    {
                        peerCommitted = true;
                    }
                    else if (!isHost &&
                             peerCommitOwn is int targetOwn &&
                             peerCommitPeer is int targetPeer &&
                             paths.TryGetValue((targetOwn, targetPeer), out var adoptedEndpoint) &&
                             TrySelectPair(targetOwn, targetPeer, adoptedEndpoint))
                    {
                        // Both sides picked a different first-ack path simultaneously. The host's
                        // committed pair wins; the controller adopts it (after confirming it saw the
                        // host's probe/ack on that socket) and re-commits so both converge on one pair.
                        peerCommitted = true;
                        currentOwn = targetOwn;
                        currentPeer = targetPeer;
                    }
                }

                if (localReady)
                {
                    if (useV2 && selectedOwn is int commitOwn && selectedPeer is int commitPeer)
                    {
                        if (sentCommitOwn != commitOwn || sentCommitPeer != commitPeer)
                        {
                            var commit = new P2PMessage
                            {
                                Type = "commit",
                                Socket = commitOwn,
                                PeerSocket = commitPeer,
                            };
                            if (!await TrySendRelayMessageAsync(relay, Prefix + Serialize(commit), token).ConfigureAwait(false))
                            {
                                break;
                            }

                            sentCommitOwn = commitOwn;
                            sentCommitPeer = commitPeer;
                        }
                    }
                    else if (!useV2 && !legacySentCommit)
                    {
                        if (!await TrySendRelayMessageAsync(relay, Prefix + "{\"type\":\"commit\"}", token).ConfigureAwait(false))
                        {
                            break;
                        }

                        legacySentCommit = true;
                    }
                }

                var sentMatches = useV2
                    ? selectedOwn is not null && sentCommitOwn == selectedOwn && sentCommitPeer == selectedPeer
                    : legacySentCommit;
                if (localReady && sentMatches && peerCommitted)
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
                else
                {
                    committedAt = 0;
                }

                var now = Environment.TickCount64;
                if (now - lastProbeAt >= ProbeIntervalMs)
                {
                    lastProbeAt = now;
                    foreach (var candidate in activeSockets)
                    {
                        var socket = candidate.Socket;
                        if (socket is null)
                        {
                            continue;
                        }

                        foreach (var endpoint in peerEndpoints)
                        {
                            if (endpoint.AddressFamily != candidate.Family)
                            {
                                continue;
                            }

                            try
                            {
                                var packet = useV2 ? v2ProbePackets[candidate.Id] : legacyProbePacket;
                                await socket.SendToAsync(packet, SocketFlags.None, endpoint, token).ConfigureAwait(false);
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
                }

                foreach (var candidate in activeSockets)
                {
                    var socket = candidate.Socket;
                    if (socket is null)
                    {
                        continue;
                    }

                    try
                    {
                        var receivedCount = 0;
                        while (socket.Available > 0 && receivedCount++ < 64)
                        {
                            EndPoint remote = candidate.Family == AddressFamily.InterNetworkV6
                                ? new IPEndPoint(IPAddress.IPv6Any, 0)
                                : new IPEndPoint(IPAddress.Any, 0);
                            var received = await socket.ReceiveFromAsync(probeBuffer, SocketFlags.None, remote, token).ConfigureAwait(false);
                            if (received.ReceivedBytes <= 0 || received.RemoteEndPoint is not IPEndPoint rawSource)
                            {
                                continue;
                            }

                            var source = NormalizeEndpoint(rawSource);
                            var data = probeBuffer.AsSpan(0, received.ReceivedBytes);
                            if (useV2)
                            {
                                if (!TryParseProbePacketV2(data, sessionToken, out var opcode, out var peerSocketId))
                                {
                                    continue;
                                }

                                paths[(candidate.Id, peerSocketId)] = source;
                                if (opcode == ProbeOpcode)
                                {
                                    try
                                    {
                                        await socket.SendToAsync(v2AckPackets[candidate.Id], SocketFlags.None, source, token).ConfigureAwait(false);
                                    }
                                    catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException)
                                    {
                                        // Peer will keep probing.
                                    }
                                }
                                else if (selectedOwn is null)
                                {
                                    TrySelectPair(candidate.Id, peerSocketId, source);
                                }
                                else if (selectedOwn == candidate.Id && selectedPeer == peerSocketId)
                                {
                                    selectedEndpoint = source;
                                }
                            }
                            else
                            {
                                if (!TryParseLegacyProbePacket(data, sessionToken, out var opcode))
                                {
                                    continue;
                                }

                                if (opcode == ProbeOpcode)
                                {
                                    try
                                    {
                                        await socket.SendToAsync(legacyAckPacket, SocketFlags.None, source, token).ConfigureAwait(false);
                                    }
                                    catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException)
                                    {
                                        // Peer will keep probing.
                                    }
                                }
                                else
                                {
                                    localReady = true;
                                    selectedOwn = candidate.Id;
                                    selectedEndpoint = source;
                                }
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

            if (success && selectedOwn is int winningOwn && selectedOwn is not null && selectedEndpoint is not null && socketById.TryGetValue(winningOwn, out var winner))
            {
                var transportSocket = winner.DetachSocket();
                if (transportSocket is not null)
                {
                    foreach (var candidate in activeSockets)
                    {
                        if (!ReferenceEquals(candidate, winner))
                        {
                            candidate.Dispose();
                        }
                    }

                    // Remove all candidate entries before returning so the finally block cannot dispose
                    // the socket handed to UdpTransport.
                    sockets.Clear();
                    var transport = new UdpTransport(transportSocket, selectedEndpoint, sessionToken);
                    return new P2PNegotiationResult(true, transport, SupportsFailover: useFailover);
                }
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
            foreach (var candidate in sockets)
            {
                candidate.Dispose();
            }
        }
    }

    private static Socket? TryCreateSocket(AddressFamily family)
    {
        Socket? socket = null;
        try
        {
            socket = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
            UdpSocketConfig.DisableConnectionReset(socket);
            if (family == AddressFamily.InterNetworkV6)
            {
                socket.DualMode = false;
            }

            socket.Bind(new IPEndPoint(family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
            return socket;
        }
        catch
        {
            socket?.Dispose();
            return null;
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

    private static async Task<List<IPEndPoint>> ResolveReflectorsAsync(Uri relayUrl, int udpPort, CancellationToken token)
    {
        var results = new List<IPEndPoint>();
        try
        {
            var host = relayUrl.DnsSafeHost;
            if (host.StartsWith('[') && host.EndsWith(']'))
            {
                host = host[1..^1];
            }

            if (IPAddress.TryParse(host, out var literal))
            {
                var parsed = NormalizeEndpointAddress(literal);
                if (parsed is not null && parsed.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                {
                    results.Add(new IPEndPoint(parsed, udpPort));
                }

                return results;
            }

            var addresses = await Dns.GetHostAddressesAsync(host, token).ConfigureAwait(false);
            foreach (var raw in addresses)
            {
                var address = NormalizeEndpointAddress(raw);
                if (address is null || address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
                {
                    continue;
                }

                var endpoint = new IPEndPoint(address, udpPort);
                if (!results.Contains(endpoint))
                {
                    results.Add(endpoint);
                }
            }
        }
        catch
        {
            // Resolution failure leaves the peer on relay.
        }

        results.Sort((a, b) =>
        {
            var familyOrder = (a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
                .CompareTo(b.AddressFamily == AddressFamily.InterNetwork ? 0 : 1);
            return familyOrder != 0 ? familyOrder : string.CompareOrdinal(a.Address.ToString(), b.Address.ToString());
        });
        return results;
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
                    EndPoint remote = socket.AddressFamily == AddressFamily.InterNetworkV6
                        ? new IPEndPoint(IPAddress.IPv6Any, 0)
                        : new IPEndPoint(IPAddress.Any, 0);
                    var received = await socket.ReceiveFromAsync(buffer, SocketFlags.None, remote, recvCts.Token).ConfigureAwait(false);
                    if (UdpReflection.TryParseResponse(buffer.AsSpan(0, received.ReceivedBytes), nonce, out var observed) && observed is not null)
                    {
                        return NormalizeEndpoint(observed);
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
                catch (ArgumentException)
                {
                    // Shutdown raced with an in-flight receive; treated as reflection failure.
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // Reflection failure simply means no public candidate; local candidates may still work.
        }

        return null;
    }

    private static List<string> BuildCandidates(IReadOnlyList<CandidateSocket> sockets)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(IPAddress? address, int port)
        {
            if (address is null || port is < 1 or > 65535)
            {
                return;
            }

            address = NormalizeEndpointAddress(address);
            if (address is null ||
                address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6) ||
                address.Equals(IPAddress.Any) ||
                address.Equals(IPAddress.IPv6Any) ||
                address.Equals(IPAddress.Broadcast) ||
                address.IsIPv6Multicast ||
                address.IsIPv6LinkLocal)
            {
                return;
            }

            var text = address.AddressFamily == AddressFamily.InterNetworkV6
                ? $"[{address}]:{port}"
                : $"{address}:{port}";
            if (seen.Add(text) && result.Count < MaxCandidates)
            {
                result.Add(text);
            }
        }

        // Public (reflected) endpoints for every candidate socket come first so multiple ports are
        // preserved even when a host has several local interfaces. Older peers consume the first 8.
        foreach (var candidate in sockets)
        {
            if (candidate.PublicEndPoint is not null)
            {
                Add(candidate.PublicEndPoint.Address, candidate.PublicEndPoint.Port);
            }
        }

        var localV4 = ParseAddresses(EndpointParser.GetLocalIPv4Addresses());
        var localV6 = ParseAddresses(EndpointParser.GetLocalIPv6Addresses());
        foreach (var candidate in sockets)
        {
            var localAddresses = candidate.Family == AddressFamily.InterNetwork ? localV4 : localV6;
            var port = candidate.LocalEndPoint.Port;
            foreach (var address in localAddresses)
            {
                Add(address, port);
            }
        }

        return result;
    }

    private static List<IPAddress> ParseAddresses(IReadOnlyList<string> values)
    {
        var results = new List<IPAddress>();
        foreach (var value in values)
        {
            if (IPAddress.TryParse(value, out var parsed))
            {
                var normalized = NormalizeEndpointAddress(parsed);
                if (normalized is not null)
                {
                    results.Add(normalized);
                }
            }
        }

        return results;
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

            if (string.IsNullOrWhiteSpace(candidate) || candidate.Length > 64 ||
                !IPEndPoint.TryParse(candidate, out var endpoint) || endpoint is null)
            {
                continue;
            }

            endpoint = NormalizeEndpoint(endpoint);
            if (endpoint.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6) ||
                endpoint.Port is < 1 or > 65535 ||
                endpoint.Address.Equals(IPAddress.Any) ||
                endpoint.Address.Equals(IPAddress.IPv6Any) ||
                endpoint.Address.Equals(IPAddress.Broadcast) ||
                endpoint.Address.IsIPv6Multicast ||
                endpoint.Address.IsIPv6LinkLocal ||
                endpoints.Contains(endpoint))
            {
                continue;
            }

            endpoints.Add(endpoint);
        }

        return endpoints.Count > 0;
    }

    private static IPEndPoint NormalizeEndpoint(IPEndPoint endpoint)
    {
        if (endpoint.Address.IsIPv4MappedToIPv6)
        {
            return new IPEndPoint(endpoint.Address.MapToIPv4(), endpoint.Port);
        }

        return endpoint;
    }

    private static IPAddress? NormalizeEndpointAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6
            ? address
            : null;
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

    private static byte[] BuildLegacyProbePacket(byte opcode, ulong token)
    {
        var packet = new byte[LegacyProbePacketSize];
        LegacyProbeMagic.CopyTo(packet);
        packet[4] = opcode;
        BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(5, 8), token);
        return packet;
    }

    private static byte[] BuildProbePacket(byte opcode, ulong token, ushort socketId)
    {
        var packet = new byte[ProbePacketSize];
        ProbeMagic.CopyTo(packet);
        packet[4] = opcode;
        BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(5, 8), token);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(13, 2), socketId);
        return packet;
    }

    private static bool TryParseLegacyProbePacket(ReadOnlySpan<byte> data, ulong token, out byte opcode)
    {
        opcode = 0;
        if (data.Length != LegacyProbePacketSize ||
            !data[..4].SequenceEqual(LegacyProbeMagic) ||
            BinaryPrimitives.ReadUInt64BigEndian(data.Slice(5, 8)) != token)
        {
            return false;
        }

        opcode = data[4];
        return opcode is ProbeOpcode or AckOpcode;
    }

    private static bool TryParseProbePacketV2(ReadOnlySpan<byte> data, ulong token, out byte opcode, out int socketId)
    {
        opcode = 0;
        socketId = 0;
        if (data.Length != ProbePacketSize ||
            !data[..4].SequenceEqual(ProbeMagic) ||
            BinaryPrimitives.ReadUInt64BigEndian(data.Slice(5, 8)) != token)
        {
            return false;
        }

        opcode = data[4];
        if (opcode is not (ProbeOpcode or AckOpcode))
        {
            return false;
        }

        socketId = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(13, 2));
        return socketId <= MaxPeerSocketId;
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

    private sealed class CandidateSocket : IDisposable
    {
        private Socket? _socket;

        public CandidateSocket(int id, Socket socket, AddressFamily family, IPEndPoint reflector)
        {
            Id = id;
            _socket = socket;
            Family = family;
            Reflector = reflector;
            LocalEndPoint = (IPEndPoint)socket.LocalEndPoint!;
        }

        public int Id { get; }

        public AddressFamily Family { get; }

        public IPEndPoint Reflector { get; }

        public IPEndPoint LocalEndPoint { get; }

        public IPEndPoint? PublicEndPoint { get; set; }

        public Socket? Socket => _socket;

        public Socket? DetachSocket()
        {
            var socket = _socket;
            _socket = null;
            return socket;
        }

        public void Dispose()
        {
            var socket = _socket;
            _socket = null;
            try
            {
                socket?.Dispose();
            }
            catch
            {
                // ignored
            }
        }
    }

    private sealed class P2PMessage
    {
        public string? Type { get; set; }
        public int? Version { get; set; }
        public bool? Failover { get; set; }
        public string? Nonce { get; set; }
        public List<string>? Candidates { get; set; }
        public int? Socket { get; set; }
        public int? PeerSocket { get; set; }
    }
}

internal sealed record P2PNegotiationResult(bool Upgraded, ITransport Transport, bool RetainsRelay = false, bool SupportsFailover = false);

/// <summary>
/// Fallback relay transport that keeps a single background reader on the underlying relay until
/// close/dispose. Application frames consumed during P2P negotiation (and any arriving before the
/// session starts reading) are delivered first, in order; late P2P control messages are dropped.
/// </summary>
internal sealed class PumpedReplayTransport : ITransport
{
    private readonly ITransport _inner;
    private readonly ChannelReader<TransportFrame> _frames;
    private readonly CancellationTokenSource _readerCts;
    private readonly CancellationTokenSource _linkedCts;
    private readonly Task _reader;
    private int _closed;

    public PumpedReplayTransport(
        ITransport inner,
        ChannelReader<TransportFrame> frames,
        CancellationTokenSource readerCts,
        CancellationTokenSource linkedCts,
        Task reader)
    {
        _inner = inner;
        _frames = frames;
        _readerCts = readerCts;
        _linkedCts = linkedCts;
        _reader = reader;
    }

    public TransportKind Kind => _inner.Kind;

    public Task SendTextAsync(string text, CancellationToken cancellationToken = default) =>
        _inner.SendTextAsync(text, cancellationToken);

    public Task SendBinaryAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default) =>
        _inner.SendBinaryAsync(data, cancellationToken);

    public async Task<TransportFrame?> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            while (await _frames.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (_frames.TryRead(out var frame))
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

    public async Task CloseAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        StopReader();
        await _inner.CloseAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _closed, 1);
        StopReader();
        try
        {
            await _reader.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        }
        catch
        {
            // ignored
        }

        _readerCts.Dispose();
        _linkedCts.Dispose();
        await _inner.DisposeAsync().ConfigureAwait(false);
    }

    private void StopReader()
    {
        try
        {
            _readerCts.Cancel();
        }
        catch
        {
            // ignored
        }
    }
}
