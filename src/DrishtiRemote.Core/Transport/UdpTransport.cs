using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace DrishtiRemote.Core.Transport;

public sealed class UdpTransportOptions
{
    public int InitialRetransmitMs { get; init; } = 180;
    public int MaxRetransmitMs { get; init; } = 1000;
    public int KeepAliveIntervalMs { get; init; } = 5000;
    public int IdleTimeoutMs { get; init; } = 30000;
    public int SendQueueCapacity { get; init; } = 8;
}

internal interface IUdpDatagramSocket : IDisposable
{
    ValueTask<int> SendToAsync(ReadOnlyMemory<byte> data, EndPoint remoteEndPoint, CancellationToken cancellationToken);

    ValueTask<SocketReceiveFromResult> ReceiveFromAsync(Memory<byte> buffer, CancellationToken cancellationToken);
}

internal static class UdpSocketConfig
{
    private const int SioUdpConnReset = unchecked((int)0x9800000C);

    /// <summary>
    /// On Windows, an ICMP port-unreachable from an earlier probe can surface as WSAECONNRESET
    /// on a later receive. Disable that behavior so one stray probe cannot tear down a live socket.
    /// </summary>
    public static void DisableConnectionReset(Socket socket)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            socket.IOControl(SioUdpConnReset, new byte[4], null);
        }
        catch
        {
            // Best effort; receive loops also ignore transient connection-reset errors.
        }
    }
}

internal sealed class SocketDatagramSocket : IUdpDatagramSocket
{
    private readonly Socket _socket;

    public SocketDatagramSocket(Socket socket)
    {
        _socket = socket ?? throw new ArgumentNullException(nameof(socket));
        UdpSocketConfig.DisableConnectionReset(_socket);
    }

    public ValueTask<int> SendToAsync(ReadOnlyMemory<byte> data, EndPoint remoteEndPoint, CancellationToken cancellationToken) =>
        _socket.SendToAsync(data, SocketFlags.None, remoteEndPoint, cancellationToken);

    public ValueTask<SocketReceiveFromResult> ReceiveFromAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        EndPoint remote = _socket.AddressFamily == AddressFamily.InterNetworkV6
            ? new IPEndPoint(IPAddress.IPv6Any, 0)
            : new IPEndPoint(IPAddress.Any, 0);
        return _socket.ReceiveFromAsync(buffer, SocketFlags.None, remote, cancellationToken);
    }

    public void Dispose()
    {
        try
        {
            _socket.Dispose();
        }
        catch
        {
            // ignored
        }
    }
}

/// <summary>
/// Reliable, ordered, encrypted-payload-agnostic frame transport over a single UDP socket.
/// The session layer already provides end-to-end encryption and strict ordering; this transport
/// adds fragmentation, a 128-fragment sliding window with cumulative + selective ACKs, retransmission,
/// duplicate suppression, message-order delivery, keepalives, and idle timeout. A random 64-bit
/// session token in every packet rejects stray or spoofed datagrams.
/// </summary>
public sealed class UdpTransport : ITransport, IRekeyableUdpTransport
{
    public const int MaxDatagramBytes = 1200;
    public const int MaxFrameBytes = TcpTransport.MaxFrameBytes;
    public const int MaxInFlightFragments = 128;
    public const int MaxAheadMessages = 64;
    public const int MaxBufferedBytes = 32 * 1024 * 1024;
    public const int MaxInboundFrames = 1024;

    private const int HeaderSize = 16;
    private const int DataHeaderSize = 28;
    private const int AckSize = 36;
    private const int FragmentHeaderSize = 8;
    private const int MaxFragmentPayload = MaxDatagramBytes - DataHeaderSize;
    private const int MaxFragmentsPerMessage = (MaxFrameBytes + MaxFragmentPayload - 1) / MaxFragmentPayload;
    private const int ReceiveBufferBytes = 2048;

    private const byte PacketDataType = 1;
    private const byte PacketAckType = 2;
    private const byte PacketByeType = 3;
    private const byte PacketKeepAliveType = 4;
    private const byte FlagBinary = 1;

    private static ReadOnlySpan<byte> Magic => "DRU1"u8;

    private readonly IUdpDatagramSocket _socket;
    private readonly IPEndPoint _remoteEndPoint;
    private ulong _sessionToken;
    private ulong? _previousSessionToken;
    private readonly UdpTransportOptions _options;
    private readonly object _gate = new();
    private readonly Channel<TransportFrame> _inbound = Channel.CreateBounded<TransportFrame>(new BoundedChannelOptions(MaxInboundFrames)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.Wait,
        AllowSynchronousContinuations = false,
    });

    private readonly SemaphoreSlim _socketSendLock = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private readonly SemaphoreSlim _outgoingSlots;
    private readonly Queue<OutgoingMessage> _outgoing = new();
    private readonly List<InFlightFragment> _inFlight = new();
    private readonly HashSet<uint> _receivedOutOfOrder = new();
    private readonly Dictionary<uint, MessageAssembly> _assemblies = new();
    private readonly SortedDictionary<uint, CompletedMessage> _completedMessages = new();
    private readonly CancellationTokenSource _lifetime = new();

    private OutgoingMessage? _currentMessage;
    private ushort _currentFragmentIndex;
    private ushort _currentFragCount;
    private uint _currentMessageId;
    private bool _pendingAck;
    private uint _nextMessageId;
    private uint _nextSeq;
    private uint _receiveNextSeq;
    private uint _nextDeliverMessageId;
    private long _bufferedBytes;

    private Task? _receiveLoop;
    private Task? _sendLoop;
    private int _closing;
    private int _closed;
    private int _inboundCompleted;
    private int _peerClosedGracefully;

    public bool PeerClosedGracefully => Volatile.Read(ref _peerClosedGracefully) != 0;

    public void RekeySessionToken(byte[] srpSessionKey)
    {
        ArgumentNullException.ThrowIfNull(srpSessionKey);
        lock (_gate)
        {
            var oldToken = _sessionToken;
            _previousSessionToken = oldToken;
            _sessionToken = Security.Srp.DeriveP2PToken(srpSessionKey, oldToken);
        }
    }

    public UdpTransport(Socket socket, IPEndPoint remoteEndPoint, ulong sessionToken, UdpTransportOptions? options = null)
        : this(new SocketDatagramSocket(socket), remoteEndPoint, sessionToken, options)
    {
    }

    internal UdpTransport(IUdpDatagramSocket socket, IPEndPoint remoteEndPoint, ulong sessionToken, UdpTransportOptions? options = null)
    {
        _socket = socket ?? throw new ArgumentNullException(nameof(socket));
        _remoteEndPoint = remoteEndPoint ?? throw new ArgumentNullException(nameof(remoteEndPoint));
        _sessionToken = sessionToken;
        _options = options ?? new UdpTransportOptions();
        _outgoingSlots = new SemaphoreSlim(Math.Max(1, _options.SendQueueCapacity), Math.Max(1, _options.SendQueueCapacity));
        _receiveLoop = Task.Run(() => ReceiveLoopAsync());
        _sendLoop = Task.Run(() => SendLoopAsync());
    }

    public TransportKind Kind => TransportKind.DirectUdp;

    public IPEndPoint RemoteEndPoint => _remoteEndPoint;

    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    public Task SendTextAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        return SendFrameAsync(binary: false, Encoding.UTF8.GetBytes(text), cancellationToken);
    }

    public Task SendBinaryAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default) =>
        SendFrameAsync(binary: true, data.ToArray(), cancellationToken);

    private async Task SendFrameAsync(bool binary, byte[] payload, CancellationToken cancellationToken)
    {
        if (payload.Length > MaxFrameBytes)
        {
            throw new InvalidOperationException($"Frame of {payload.Length} bytes exceeds the {MaxFrameBytes} byte limit.");
        }

        if (Volatile.Read(ref _closed) != 0 || Volatile.Read(ref _closing) != 0)
        {
            throw new ObjectDisposedException(nameof(UdpTransport));
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _outgoingSlots.WaitAsync(linked.Token).ConfigureAwait(false);
        if (Volatile.Read(ref _closed) != 0 || Volatile.Read(ref _closing) != 0)
        {
            _outgoingSlots.Release();
            throw new ObjectDisposedException(nameof(UdpTransport));
        }

        lock (_gate)
        {
            _outgoing.Enqueue(new OutgoingMessage(binary, payload, _sessionToken));
        }

        _wake.Release();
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

    /// <summary>
    /// Closes the UDP path immediately without sending the graceful `bye` control packet. Used
    /// when failing over to the relay so the peer does not mistake the path change for a close.
    /// </summary>
    public void Abort()
    {
        if (Interlocked.Exchange(ref _closing, 1) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _closed, 1);
        CompleteInbound();
    }

    public async Task CloseAsync()
    {
        if (Interlocked.Exchange(ref _closing, 1) != 0)
        {
            return;
        }

        // Let already-queued frames (such as a graceful encrypted disconnect control) finish
        // sending and being acknowledged before the bye packet closes the peer's inbound stream.
        var drainDeadline = Environment.TickCount64 + 500;
        while (Environment.TickCount64 < drainDeadline)
        {
            bool drained;
            lock (_gate)
            {
                drained = _outgoing.Count == 0 && _currentMessage is null && _inFlight.Count == 0;
            }

            if (drained)
            {
                break;
            }

            await Task.Delay(10).ConfigureAwait(false);
        }

        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        try
        {
            using var cts = new CancellationTokenSource(250);
            await SendDatagramRawAsync(BuildControlPacket(PacketByeType), cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best effort notification; the peer also has an idle timeout.
        }

        CompleteInbound();
    }

    private void CompleteInbound()
    {
        if (Interlocked.Exchange(ref _inboundCompleted, 1) != 0)
        {
            return;
        }

        _inbound.Writer.TryComplete();
        try
        {
            _lifetime.Cancel();
        }
        catch
        {
            // ignored
        }

        try
        {
            _wake.Release();
        }
        catch
        {
            // ignored
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[ReceiveBufferBytes];
        try
        {
            while (!_lifetime.IsCancellationRequested && Volatile.Read(ref _closed) == 0)
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                timeoutCts.CancelAfter(Math.Max(50, _options.IdleTimeoutMs));
                SocketReceiveFromResult result;
                try
                {
                    result = await _socket.ReceiveFromAsync(buffer, timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    if (_lifetime.IsCancellationRequested)
                    {
                        break;
                    }

                    // No valid packets from the peer for the whole idle window.
                    break;
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
                {
                    // A stray ICMP port-unreachable from an earlier probe must not close the session.
                    continue;
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException)
                {
                    break;
                }

                if (result.ReceivedBytes <= 0 || result.RemoteEndPoint is not IPEndPoint remote || !remote.Equals(_remoteEndPoint))
                {
                    continue;
                }

                try
                {
                    await HandleDatagramAsync(buffer.AsMemory(0, result.ReceivedBytes), result.RemoteEndPoint).ConfigureAwait(false);
                }
                catch
                {
                    // Malformed datagrams and best-effort send failures must not kill the receive loop.
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _closed, 1);
            CompleteInbound();
        }
    }

    private async Task SendLoopAsync()
    {
        try
        {
            var keepAliveDue = Environment.TickCount64 + Math.Max(100, _options.KeepAliveIntervalMs);
            var initialRto = Math.Max(20, _options.InitialRetransmitMs);
            var maxRto = Math.Max(initialRto, _options.MaxRetransmitMs);
            while (!_lifetime.IsCancellationRequested && Volatile.Read(ref _closed) == 0)
            {
                var now = Environment.TickCount64;
                List<byte[]>? packets = null;
                byte[]? ackPacket = null;
                var releaseSlots = 0;
                long nextDue = long.MaxValue;

                lock (_gate)
                {
                    if (Volatile.Read(ref _closed) != 0)
                    {
                        break;
                    }

                    if (_pendingAck)
                    {
                        _pendingAck = false;
                        ComputeAckLocked(out var ackSeq, out var sackLow, out var sackHigh);
                        ackPacket = BuildAckPacket(ackSeq, sackLow, sackHigh);
                    }

                    foreach (var fragment in _inFlight)
                    {
                        if (fragment.NextRetryAt <= now)
                        {
                            var shift = Math.Min(fragment.Retries, 4);
                            var retryDelay = Math.Min(maxRto, initialRto * (1 << shift));
                            fragment.Retries++;
                            fragment.NextRetryAt = now + Math.Max(1, retryDelay);
                            (packets ??= []).Add(fragment.Datagram);
                        }

                        if (fragment.NextRetryAt < nextDue)
                        {
                            nextDue = fragment.NextRetryAt;
                        }
                    }

                    while (_inFlight.Count < MaxInFlightFragments)
                    {
                        if (_currentMessage is null)
                        {
                            if (_outgoing.Count == 0)
                            {
                                break;
                            }

                            _currentMessage = _outgoing.Dequeue();
                            _currentFragmentIndex = 0;
                            _currentFragCount = (ushort)(_currentMessage.Payload.Length == 0
                                ? 1
                                : (_currentMessage.Payload.Length + MaxFragmentPayload - 1) / MaxFragmentPayload);
                            _currentMessageId = _nextMessageId++;
                        }

                        var offset = _currentFragmentIndex * MaxFragmentPayload;
                        var remaining = _currentMessage.Payload.Length - offset;
                        var length = _currentMessage.Payload.Length == 0 ? 0 : Math.Min(MaxFragmentPayload, Math.Max(0, remaining));
                        var seq = _nextSeq++;
                        var retryAt = now + initialRto;
                        var datagram = BuildDataPacket(
                            seq,
                            _currentMessageId,
                            _currentFragmentIndex,
                            _currentFragCount,
                            _currentMessage.Binary,
                            _currentMessage.Token,
                            _currentMessage.Payload.AsSpan(offset, length));
                        _inFlight.Add(new InFlightFragment(seq, datagram, retryAt));
                        (packets ??= []).Add(datagram);
                        _currentFragmentIndex++;
                        if (_currentFragmentIndex >= _currentFragCount)
                        {
                            _currentMessage = null;
                            releaseSlots++;
                        }

                        if (retryAt < nextDue)
                        {
                            nextDue = retryAt;
                        }
                    }

                    if (now >= keepAliveDue)
                    {
                        (packets ??= []).Add(BuildControlPacket(PacketKeepAliveType));
                        keepAliveDue = now + Math.Max(100, _options.KeepAliveIntervalMs);
                    }

                    if (keepAliveDue < nextDue)
                    {
                        nextDue = keepAliveDue;
                    }
                }

                if (releaseSlots > 0)
                {
                    _outgoingSlots.Release(releaseSlots);
                }

                if (ackPacket is not null)
                {
                    try
                    {
                        await SendDatagramRawAsync(ackPacket, _lifetime.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        // ACK loss is recovered by retransmission.
                    }
                }

                if (packets is not null)
                {
                    foreach (var packet in packets)
                    {
                        await SendDatagramRawAsync(packet, _lifetime.Token).ConfigureAwait(false);
                    }
                }

                var due = nextDue == long.MaxValue ? now + 1000 : nextDue;
                var delay = (int)Math.Clamp(due - Environment.TickCount64, 1, 1000);
                try
                {
                    await _wake.WaitAsync(delay, _lifetime.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        catch
        {
            // Socket/transport failure: mark closed and complete the inbound channel.
        }
        finally
        {
            Interlocked.Exchange(ref _closed, 1);
            CompleteInbound();
        }
    }

    private async Task<bool> HandleDatagramAsync(ReadOnlyMemory<byte> data, EndPoint remote)
    {
        var span = data.Span;
        if (span.Length < HeaderSize || !span[..4].SequenceEqual(Magic))
        {
            return false;
        }

        var packetToken = BinaryPrimitives.ReadUInt64BigEndian(span.Slice(8, 8));
        var type = span[4];
        var flags = span[5];
        lock (_gate)
        {
            if (packetToken == _sessionToken)
            {
                if (_previousSessionToken.HasValue)
                {
                    _previousSessionToken = null;
                }
            }
            else if (!_previousSessionToken.HasValue || packetToken != _previousSessionToken.Value || type == PacketByeType)
            {
                return false;
            }
        }
        switch (type)
        {
            case PacketDataType:
            {
                if (span.Length < DataHeaderSize)
                {
                    return false;
                }

                var seq = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(16, 4));
                var messageId = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(20, 4));
                var fragmentIndex = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(24, 2));
                var fragmentCount = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(26, 2));
                var payload = span[DataHeaderSize..];
                if (payload.Length > MaxFragmentPayload ||
                    fragmentCount == 0 ||
                    fragmentCount > MaxFragmentsPerMessage ||
                    fragmentIndex >= fragmentCount)
                {
                    return false;
                }

                var binary = (flags & FlagBinary) != 0;
                bool shouldWakeAck = false;
                bool overflowed = false;
                lock (_gate)
                {
                    if (ProcessDataLocked(seq, messageId, fragmentIndex, fragmentCount, binary, payload, out overflowed))
                    {
                        if (!_pendingAck)
                        {
                            _pendingAck = true;
                            shouldWakeAck = true;
                        }
                    }
                }

                if (overflowed)
                {
                    Interlocked.Exchange(ref _closed, 1);
                    CompleteInbound();
                    return false;
                }

                if (shouldWakeAck)
                {
                    _wake.Release();
                }

                return true;
            }

            case PacketAckType:
            {
                if (span.Length != AckSize)
                {
                    return false;
                }

                var ackSeq = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(16, 4));
                var sackLow = BinaryPrimitives.ReadUInt64BigEndian(span.Slice(20, 8));
                var sackHigh = BinaryPrimitives.ReadUInt64BigEndian(span.Slice(28, 8));
                if (HandleAck(ackSeq, sackLow, sackHigh))
                {
                    _wake.Release();
                }

                return true;
            }

            case PacketKeepAliveType:
                return span.Length == HeaderSize;

            case PacketByeType:
                if (span.Length != HeaderSize)
                {
                    return false;
                }

                Volatile.Write(ref _peerClosedGracefully, 1);
                Interlocked.Exchange(ref _closed, 1);
                CompleteInbound();
                return true;

            default:
                return false;
        }
    }

    private bool ProcessDataLocked(uint seq, uint messageId, ushort fragmentIndex, ushort fragmentCount, bool binary, ReadOnlySpan<byte> payload, out bool overflowed)
    {
        overflowed = false;
        // Fragments of already-delivered messages are acknowledged again so the sender stops retransmitting.
        if (messageId < _nextDeliverMessageId)
        {
            return true;
        }

        uint messageAhead = unchecked(messageId - _nextDeliverMessageId);
        if (messageAhead >= MaxAheadMessages)
        {
            return false;
        }

        if (_assemblies.TryGetValue(messageId, out var existingAssembly))
        {
            if (existingAssembly.FragmentCount != fragmentCount || existingAssembly.Binary != binary)
            {
                return false;
            }
        }

        if (_bufferedBytes + payload.Length > MaxBufferedBytes)
        {
            return false;
        }

        var duplicateSeq = false;
        if (seq < _receiveNextSeq)
        {
            duplicateSeq = true;
        }
        else
        {
            uint ahead = unchecked(seq - _receiveNextSeq);
            if (ahead > 512)
            {
                return false;
            }

            if (!_receivedOutOfOrder.Add(seq))
            {
                duplicateSeq = true;
            }
            else
            {
                while (_receivedOutOfOrder.Remove(_receiveNextSeq))
                {
                    _receiveNextSeq++;
                }
            }
        }

        if (!duplicateSeq)
        {
            StoreFragmentLocked(messageId, fragmentIndex, fragmentCount, binary, payload, out overflowed);
        }

        return !overflowed;
    }

    private void StoreFragmentLocked(uint messageId, ushort fragmentIndex, ushort fragmentCount, bool binary, ReadOnlySpan<byte> payload, out bool overflowed)
    {
        overflowed = false;
        if (!_assemblies.TryGetValue(messageId, out var assembly))
        {
            assembly = new MessageAssembly(fragmentCount, binary);
            _assemblies[messageId] = assembly;
        }

        if (assembly.Parts[fragmentIndex] is not null)
        {
            return;
        }

        var copy = payload.ToArray();
        assembly.Parts[fragmentIndex] = copy;
        assembly.Received++;
        assembly.TotalBytes += copy.Length;
        _bufferedBytes += copy.Length;
        if (assembly.Received < assembly.FragmentCount)
        {
            return;
        }

        var data = new byte[assembly.TotalBytes];
        var offset = 0;
        foreach (var part in assembly.Parts)
        {
            part!.CopyTo(data, offset);
            offset += part.Length;
        }

        _assemblies.Remove(messageId);
        _completedMessages[messageId] = new CompletedMessage(binary, data);
        while (_completedMessages.Remove(_nextDeliverMessageId, out var completed))
        {
            _bufferedBytes -= completed.Data.Length;
            if (_bufferedBytes < 0)
            {
                _bufferedBytes = 0;
            }

            if (!_inbound.Writer.TryWrite(completed.Binary
                    ? new TransportFrame.Binary(completed.Data)
                    : new TransportFrame.Text(Encoding.UTF8.GetString(completed.Data))))
            {
                overflowed = true;
                break;
            }

            _nextDeliverMessageId++;
        }
    }

    private void ComputeAckLocked(out uint ackSeq, out ulong sackLow, out ulong sackHigh)
    {
        ackSeq = _receiveNextSeq;
        sackLow = 0;
        sackHigh = 0;
        foreach (var seq in _receivedOutOfOrder)
        {
            uint delta = unchecked(seq - ackSeq);
            if (delta < 64)
            {
                sackLow |= 1UL << (int)delta;
            }
            else if (delta < 128)
            {
                sackHigh |= 1UL << (int)(delta - 64);
            }
        }
    }

    private bool HandleAck(uint ackSeq, ulong sackLow, ulong sackHigh)
    {
        lock (_gate)
        {
            var removed = false;
            for (var i = _inFlight.Count - 1; i >= 0; i--)
            {
                var seq = _inFlight[i].Seq;
                var acked = seq < ackSeq;
                if (!acked)
                {
                    var delta = unchecked(seq - ackSeq);
                    if (delta < 64)
                    {
                        acked = ((sackLow >> (int)delta) & 1UL) != 0;
                    }
                    else if (delta < 128)
                    {
                        acked = ((sackHigh >> (int)(delta - 64)) & 1UL) != 0;
                    }
                }

                if (acked)
                {
                    _inFlight.RemoveAt(i);
                    removed = true;
                }
            }

            return removed;
        }
    }

    private byte[] BuildDataPacket(uint seq, uint messageId, ushort fragmentIndex, ushort fragmentCount, bool binary, ulong token, ReadOnlySpan<byte> payload)
    {
        var packet = new byte[DataHeaderSize + payload.Length];
        WriteHeader(packet, PacketDataType, binary ? FlagBinary : (byte)0, token);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(16, 4), seq);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(20, 4), messageId);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(24, 2), fragmentIndex);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(26, 2), fragmentCount);
        payload.CopyTo(packet.AsSpan(DataHeaderSize));
        return packet;
    }

    private byte[] BuildAckPacket(uint ackSeq, ulong sackLow, ulong sackHigh)
    {
        var packet = new byte[AckSize];
        WriteHeader(packet, PacketAckType, 0);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(16, 4), ackSeq);
        BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(20, 8), sackLow);
        BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(28, 8), sackHigh);
        return packet;
    }

    private byte[] BuildControlPacket(byte type)
    {
        var packet = new byte[HeaderSize];
        WriteHeader(packet, type, 0);
        return packet;
    }

    private void WriteHeader(byte[] packet, byte type, byte flags)
    {
        ulong token;
        lock (_gate)
        {
            token = _sessionToken;
        }

        WriteHeader(packet, type, flags, token);
    }

    private static void WriteHeader(byte[] packet, byte type, byte flags, ulong token)
    {
        Magic.CopyTo(packet);
        packet[4] = type;
        packet[5] = flags;
        packet[6] = 0;
        packet[7] = 0;
        BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(8, 8), token);
    }

    private async Task SendDatagramRawAsync(byte[] packet, CancellationToken cancellationToken)
    {
        await _socketSendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _socket.SendToAsync(packet, _remoteEndPoint, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _socketSendLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync().ConfigureAwait(false);
        try
        {
            var loops = Task.WhenAll(_receiveLoop ?? Task.CompletedTask, _sendLoop ?? Task.CompletedTask);
            await loops.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            // ignored
        }

        _socket.Dispose();
    }

    private sealed record OutgoingMessage(bool Binary, byte[] Payload, ulong Token);

    private sealed class InFlightFragment
    {
        public InFlightFragment(uint seq, byte[] datagram, long retryAt)
        {
            Seq = seq;
            Datagram = datagram;
            NextRetryAt = retryAt;
        }

        public uint Seq { get; }
        public byte[] Datagram { get; }
        public long NextRetryAt { get; set; }
        public int Retries { get; set; }
    }

    private sealed class MessageAssembly
    {
        public MessageAssembly(ushort fragmentCount, bool binary)
        {
            FragmentCount = fragmentCount;
            Binary = binary;
            Parts = new byte[]?[fragmentCount];
        }

        public ushort FragmentCount { get; }
        public bool Binary { get; }
        public byte[]?[] Parts { get; }
        public int Received { get; set; }
        public int TotalBytes { get; set; }
    }

    private sealed record CompletedMessage(bool Binary, byte[] Data);
}
