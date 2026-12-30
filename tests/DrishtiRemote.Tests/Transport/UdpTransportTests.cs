using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using DrishtiRemote.Core.Transport;

namespace DrishtiRemote.Tests.Transport;

public class UdpTransportTests
{
    private sealed class MemoryUdpNetwork
    {
        private readonly Dictionary<IPEndPoint, MemoryUdpSocket> _sockets = new();
        private int _nextPort = 31000;

        public MemoryUdpSocket CreateSocket()
        {
            var endpoint = new IPEndPoint(IPAddress.Loopback, Interlocked.Increment(ref _nextPort));
            var socket = new MemoryUdpSocket(this, endpoint);
            _sockets[endpoint] = socket;
            return socket;
        }

        public void Send(IPEndPoint from, IPEndPoint to, byte[] data)
        {
            if (_sockets.TryGetValue(to, out var target))
            {
                target.Deliver(from, data);
            }
        }
    }

    private sealed class MemoryUdpSocket : IUdpDatagramSocket
    {
        private readonly MemoryUdpNetwork _network;
        private readonly Channel<(EndPoint Remote, byte[] Data)> _inbound = Channel.CreateUnbounded<(EndPoint, byte[])>();
        private int _dataSent;
        private int _ackSent;
        private int _disposed;
        private int _datagramsSent;
        private int _dataPacketsSent;
        private int _ackPacketsSent;
        private int _droppedCount;

        public MemoryUdpSocket(MemoryUdpNetwork network, IPEndPoint localEndPoint)
        {
            _network = network;
            LocalEndPoint = localEndPoint;
        }

        public IPEndPoint LocalEndPoint { get; }

        public Func<int, byte[], bool>? ShouldDrop { get; set; }

        public Func<int, byte[], int>? DelayMs { get; set; }

        public bool DuplicateAll { get; set; }

        public int DatagramsSent => Volatile.Read(ref _datagramsSent);

        public int DataPacketsSent => Volatile.Read(ref _dataPacketsSent);

        public int AckPacketsSent => Volatile.Read(ref _ackPacketsSent);

        public int DroppedCount => Volatile.Read(ref _droppedCount);

        public ValueTask<int> SendToAsync(ReadOnlyMemory<byte> data, EndPoint remoteEndPoint, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(MemoryUdpSocket));
            }

            var bytes = data.ToArray();
            var type = bytes.Length >= 6 ? bytes[4] : (byte)0;
            int ordinal;
            if (type == 1)
            {
                ordinal = Interlocked.Increment(ref _dataSent);
                Interlocked.Increment(ref _dataPacketsSent);
            }
            else if (type == 2)
            {
                ordinal = Interlocked.Increment(ref _ackSent);
                Interlocked.Increment(ref _ackPacketsSent);
            }
            else
            {
                ordinal = 0;
            }

            Interlocked.Increment(ref _datagramsSent);
            if (ShouldDrop?.Invoke(ordinal, bytes) == true)
            {
                Interlocked.Increment(ref _droppedCount);
                return ValueTask.FromResult(bytes.Length);
            }

            var delay = DelayMs?.Invoke(ordinal, bytes) ?? 0;
            if (delay <= 0)
            {
                _network.Send(LocalEndPoint, (IPEndPoint)remoteEndPoint, bytes);
                if (DuplicateAll)
                {
                    _network.Send(LocalEndPoint, (IPEndPoint)remoteEndPoint, bytes);
                }
            }
            else
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(delay).ConfigureAwait(false);
                    _network.Send(LocalEndPoint, (IPEndPoint)remoteEndPoint, bytes);
                });
            }

            return ValueTask.FromResult(bytes.Length);
        }

        public async ValueTask<SocketReceiveFromResult> ReceiveFromAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            var (remote, data) = await _inbound.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            var count = Math.Min(buffer.Length, data.Length);
            data.AsSpan(0, count).CopyTo(buffer.Span);
            return new SocketReceiveFromResult { ReceivedBytes = count, RemoteEndPoint = remote };
        }

        public void Deliver(EndPoint remote, byte[] data)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                _inbound.Writer.TryWrite((remote, data));
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _inbound.Writer.TryComplete();
            }
        }
    }

    private static UdpTransportOptions FastOptions(int idleTimeoutMs = 5000) => new()
    {
        InitialRetransmitMs = 40,
        MaxRetransmitMs = 200,
        KeepAliveIntervalMs = 500,
        IdleTimeoutMs = idleTimeoutMs,
    };

    private static (UdpTransport A, UdpTransport B, MemoryUdpSocket SocketA, MemoryUdpSocket SocketB) CreatePair(
        UdpTransportOptions? options = null,
        ulong token = 0x1122334455667788UL)
    {
        var network = new MemoryUdpNetwork();
        var socketA = network.CreateSocket();
        var socketB = network.CreateSocket();
        var transportA = new UdpTransport(socketA, socketB.LocalEndPoint, token, options ?? FastOptions());
        var transportB = new UdpTransport(socketB, socketA.LocalEndPoint, token, options ?? FastOptions());
        return (transportA, transportB, socketA, socketB);
    }

    [Fact]
    public async Task SmallTextAndBinary_RoundTrip()
    {
        var (a, b, _, _) = CreatePair();
        await using var _a = a;
        await using var _b = b;

        await a.SendTextAsync("hello udp");
        var text = await b.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(new TransportFrame.Text("hello udp"), text);

        var binary = new byte[] { 1, 2, 3, 4, 5 };
        await b.SendBinaryAsync(binary);
        var received = await a.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2));
        var frame = Assert.IsType<TransportFrame.Binary>(received);
        Assert.Equal(binary, frame.Data);
    }

    [Fact]
    public async Task EmptyFrames_RoundTrip()
    {
        var (a, b, _, _) = CreatePair();
        await using var _a = a;
        await using var _b = b;

        await a.SendTextAsync(string.Empty);
        await a.SendBinaryAsync(ReadOnlyMemory<byte>.Empty);
        Assert.Equal(new TransportFrame.Text(string.Empty), await b.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2)));
        var binary = Assert.IsType<TransportFrame.Binary>(await b.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Empty(binary.Data);
    }

    [Fact]
    public async Task LargeFragmentedFrame_RoundTripsExactlyAcrossMultipleWindows()
    {
        var (a, b, _, _) = CreatePair();
        await using var _a = a;
        await using var _b = b;

        var payload = new byte[300_000];
        new Random(1234).NextBytes(payload);
        await a.SendBinaryAsync(payload).WaitAsync(TimeSpan.FromSeconds(5));
        var received = await b.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(15));
        var frame = Assert.IsType<TransportFrame.Binary>(received);
        Assert.Equal(payload, frame.Data);
    }

    [Fact]
    public async Task MultipleMessages_PreserveOrderAndTypes()
    {
        var (a, b, _, _) = CreatePair();
        await using var _a = a;
        await using var _b = b;

        for (var i = 0; i < 20; i++)
        {
            if (i % 2 == 0)
            {
                await a.SendTextAsync($"message-{i}");
            }
            else
            {
                await a.SendBinaryAsync(new byte[] { (byte)i, (byte)(i + 1), (byte)(i + 2) });
            }
        }

        for (var i = 0; i < 20; i++)
        {
            var frame = await b.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));
            if (i % 2 == 0)
            {
                Assert.Equal(new TransportFrame.Text($"message-{i}"), frame);
            }
            else
            {
                var binary = Assert.IsType<TransportFrame.Binary>(frame);
                Assert.Equal(new byte[] { (byte)i, (byte)(i + 1), (byte)(i + 2) }, binary.Data);
            }
        }
    }

    [Fact]
    public async Task OversizedFrame_IsRejected()
    {
        var (a, b, _, _) = CreatePair();
        await using var _a = a;
        await using var _b = b;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            a.SendBinaryAsync(new byte[UdpTransport.MaxFrameBytes + 1]));
    }

    [Fact]
    public async Task PacketLoss_RetransmitsAndDeliversInOrder()
    {
        var (a, b, socketA, _) = CreatePair();
        await using var _a = a;
        await using var _b = b;

        socketA.ShouldDrop = (ordinal, data) =>
        {
            var type = data[4];
            if (type == 1)
            {
                // Drop every fifth data packet (including some retransmissions) and the first few ACK-triggering packets.
                return ordinal % 5 == 0 || ordinal is 1 or 2;
            }

            if (type == 2)
            {
                return ordinal <= 2;
            }

            return false;
        };

        var payload = new byte[120_000];
        new Random(99).NextBytes(payload);
        await a.SendBinaryAsync(payload).WaitAsync(TimeSpan.FromSeconds(5));
        var received = await b.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(15));
        var frame = Assert.IsType<TransportFrame.Binary>(received);
        Assert.Equal(payload, frame.Data);
        Assert.True(socketA.DroppedCount > 0);
        Assert.True(socketA.DataPacketsSent > payload.Length / (UdpTransport.MaxDatagramBytes - 16 - 12) + 1);
    }

    [Fact]
    public async Task ReorderedAndDuplicatePackets_AreReassembledOnce()
    {
        var (a, b, socketA, socketB) = CreatePair();
        await using var _a = a;
        await using var _b = b;

        socketA.DuplicateAll = true;
        var firstData = 1;
        socketA.DelayMs = (ordinal, data) =>
        {
            if (data[4] == 1 && Interlocked.Exchange(ref firstData, 0) == 1)
            {
                return 60;
            }

            return 0;
        };
        socketB.DuplicateAll = true;

        var payload = new byte[25_000];
        new Random(7).NextBytes(payload);
        await a.SendTextAsync("first");
        await a.SendBinaryAsync(payload).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(new TransportFrame.Text("first"), await b.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        var binary = Assert.IsType<TransportFrame.Binary>(await b.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(payload, binary.Data);
    }

    [Fact]
    public async Task SimultaneousBidirectionalTransfer_DeliversBothWays()
    {
        var (a, b, _, _) = CreatePair();
        await using var _a = a;
        await using var _b = b;

        var payloadA = new byte[80_000];
        var payloadB = new byte[60_000];
        new Random(1).NextBytes(payloadA);
        new Random(2).NextBytes(payloadB);

        var sendA = Task.Run(async () =>
        {
            await a.SendBinaryAsync(payloadA);
            await a.SendTextAsync("done-a");
        });
        var sendB = Task.Run(async () =>
        {
            await b.SendBinaryAsync(payloadB);
            await b.SendTextAsync("done-b");
        });
        await Task.WhenAll(sendA, sendB).WaitAsync(TimeSpan.FromSeconds(5));

        var bFrames = new List<TransportFrame>();
        var aFrames = new List<TransportFrame>();
        for (var i = 0; i < 2; i++)
        {
            bFrames.Add((await b.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(10)))!);
            aFrames.Add((await a.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(10)))!);
        }

        Assert.Equal(payloadA, Assert.IsType<TransportFrame.Binary>(bFrames[0]).Data);
        Assert.Equal(new TransportFrame.Text("done-a"), bFrames[1]);
        Assert.Equal(payloadB, Assert.IsType<TransportFrame.Binary>(aFrames[0]).Data);
        Assert.Equal(new TransportFrame.Text("done-b"), aFrames[1]);
    }

    [Fact]
    public async Task Close_SendsQueuedFrameBeforeBye()
    {
        var (a, b, _, _) = CreatePair();
        await using var _a = a;
        await using var _b = b;

        await a.SendTextAsync("disconnect-notice");
        await a.CloseAsync();

        var frame = await b.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(new TransportFrame.Text("disconnect-notice"), frame);
        Assert.Null(await b.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task Close_NotifiesPeerAndRejectsFurtherSends()
    {
        var (a, b, _, _) = CreatePair();
        await using var _a = a;
        await using var _b = b;

        await a.CloseAsync();
        var frame = await b.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Null(frame);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => a.SendTextAsync("nope"));
        await a.CloseAsync();
    }

    [Fact]
    public async Task IdleTimeout_EndsReceiveWithNull()
    {
        var options = new UdpTransportOptions
        {
            InitialRetransmitMs = 50,
            KeepAliveIntervalMs = 5000,
            IdleTimeoutMs = 120,
        };
        var (a, b, _, _) = CreatePair(options);
        await using var _a = a;
        await using var _b = b;

        var frame = await b.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Null(frame);
    }

    [Fact]
    public async Task WrongTokenOrForeignEndpoint_IsIgnored()
    {
        var network = new MemoryUdpNetwork();
        var socketA = network.CreateSocket();
        var socketB = network.CreateSocket();
        var socketC = network.CreateSocket();
        var a = new UdpTransport(socketA, socketB.LocalEndPoint, 0x1111UL, FastOptions());
        var b = new UdpTransport(socketB, socketA.LocalEndPoint, 0x1111UL, FastOptions());
        var c = new UdpTransport(socketC, socketB.LocalEndPoint, 0x2222UL, FastOptions());
        await using var _a = a;
        await using var _b = b;
        await using var _c = c;

        await c.SendTextAsync("wrong token");
        await a.SendTextAsync("right token");
        var frame = await b.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(new TransportFrame.Text("right token"), frame);
    }
}
