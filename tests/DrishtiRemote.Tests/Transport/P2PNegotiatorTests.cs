using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Transport;

namespace DrishtiRemote.Tests.Transport;

public class P2PNegotiatorTests
{
    private sealed class RecordingReflector : IDisposable
    {
        private readonly Socket _socket;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public RecordingReflector(AddressFamily family)
        {
            _socket = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
            if (family == AddressFamily.InterNetworkV6)
            {
                _socket.DualMode = false;
            }

            _socket.Bind(new IPEndPoint(family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Loopback : IPAddress.Loopback, 0));
            Port = ((IPEndPoint)_socket.LocalEndPoint!).Port;
            _loop = Task.Run(LoopAsync);
        }

        public int Port { get; }

        public ConcurrentDictionary<int, byte> ClientPorts { get; } = new();

        private async Task LoopAsync()
        {
            var buffer = new byte[512];
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    EndPoint remote = _socket.AddressFamily == AddressFamily.InterNetworkV6
                        ? new IPEndPoint(IPAddress.IPv6Any, 0)
                        : new IPEndPoint(IPAddress.Any, 0);
                    var result = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, remote, _cts.Token).ConfigureAwait(false);
                    if (!UdpReflection.TryParseRequest(buffer.AsSpan(0, result.ReceivedBytes), out var nonce) ||
                        result.RemoteEndPoint is not IPEndPoint source)
                    {
                        continue;
                    }

                    ClientPorts.TryAdd(source.Port, 0);
                    var address = source.Address.IsIPv4MappedToIPv6 ? source.Address.MapToIPv4() : source.Address;
                    var response = UdpReflection.BuildResponse(nonce, address, source.Port);
                    await _socket.SendToAsync(response, SocketFlags.None, result.RemoteEndPoint, _cts.Token).ConfigureAwait(false);
                }
            }
            catch
            {
                // Closed or unsupported.
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _socket.Dispose();
            try
            {
                _loop.Wait(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // ignored
            }
        }
    }

    private static RecordingReflector? TryCreateReflector(AddressFamily family)
    {
        try
        {
            return new RecordingReflector(family);
        }
        catch (Exception ex) when (ex is SocketException or NotSupportedException)
        {
            return null;
        }
    }

    private static async Task<(TcpTransport Client, TcpTransport Server)> CreateTcpPairAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var connectTask = TcpTransport.ConnectAsync("127.0.0.1", port);
            var accepted = await listener.AcceptTcpClientAsync();
            var server = TcpTransport.FromConnectedClient(accepted);
            var client = await connectTask;
            return (client, server);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task ProbeTimeout_SendsAbortAndConsumesPeerAbortBeforeFallback()
    {
        var (client, server) = await CreateTcpPairAsync();
        await using var _client = client;
        await using var _server = server;

        var peerTask = Task.Run(async () =>
        {
            var offer = Assert.IsType<TransportFrame.Text>(await server.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.StartsWith("drishti-p2p:", offer.Value, StringComparison.Ordinal);
            Assert.Contains("\"type\":\"offer\"", offer.Value, StringComparison.Ordinal);

            await server.SendTextAsync(
                "drishti-p2p:{\"type\":\"offer\",\"version\":1,\"nonce\":\"11111111111111111111111111111111\",\"candidates\":[\"192.0.2.1:9\"]}");

            var abort = Assert.IsType<TransportFrame.Text>(await server.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Contains("\"type\":\"abort\"", abort.Value, StringComparison.Ordinal);
            await server.SendTextAsync("drishti-p2p:{\"type\":\"abort\"}");
            await server.SendTextAsync("after-abort");
        });

        var result = await P2PNegotiator.TryUpgradeAsync(
            client,
            isHost: false,
            new Uri("ws://127.0.0.1:1"),
            udpReflectorPort: 1,
            TimeSpan.FromMilliseconds(500),
            CancellationToken.None);

        Assert.False(result.Upgraded);
        await peerTask.WaitAsync(TimeSpan.FromSeconds(5));
        var after = Assert.IsType<TransportFrame.Text>(await result.Transport.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("after-abort", after.Value);
        await result.Transport.DisposeAsync();
    }

    [Fact]
    public async Task LoopbackHolePunch_UsesMultipleCandidatePortsAndUpgrades()
    {
        using var reflector = TryCreateReflector(AddressFamily.InterNetwork);
        if (reflector is null)
        {
            return;
        }

        var (clientRelay, hostRelay) = await CreateTcpPairAsync();
        await using var _clientRelay = clientRelay;
        await using var _hostRelay = hostRelay;
        var relayUrl = new Uri("ws://127.0.0.1:1");

        var hostTask = Task.Run(() => P2PNegotiator.TryUpgradeAsync(
            hostRelay,
            isHost: true,
            relayUrl,
            reflector.Port,
            TimeSpan.FromSeconds(3),
            CancellationToken.None));
        var controllerTask = Task.Run(() => P2PNegotiator.TryUpgradeAsync(
            clientRelay,
            isHost: false,
            relayUrl,
            reflector.Port,
            TimeSpan.FromSeconds(3),
            CancellationToken.None));
        var results = await Task.WhenAll(hostTask, controllerTask).WaitAsync(TimeSpan.FromSeconds(8));

        Assert.True(results[0].Upgraded);
        Assert.True(results[1].Upgraded);
        Assert.Equal(TransportKind.DirectUdp, results[0].Transport.Kind);
        Assert.Equal(TransportKind.DirectUdp, results[1].Transport.Kind);
        Assert.True(reflector.ClientPorts.Count >= 2, $"Expected multiple UDP candidate ports, saw {reflector.ClientPorts.Count}.");
        var hostUdp = Assert.IsType<UdpTransport>(Assert.IsType<FailoverTransport>(results[0].Transport).PrimaryTransport);
        Assert.Equal(AddressFamily.InterNetwork, hostUdp.RemoteEndPoint.AddressFamily);

        await results[1].Transport.SendTextAsync("multi-port-p2p");
        var frame = Assert.IsType<TransportFrame.Text>(
            await results[0].Transport.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("multi-port-p2p", frame.Value);
        await results[0].Transport.DisposeAsync();
        await results[1].Transport.DisposeAsync();
    }

    [Fact]
    public async Task LoopbackHolePunch_OverIPv6UpgradesToDirectUdp()
    {
        using var reflector = TryCreateReflector(AddressFamily.InterNetworkV6);
        if (reflector is null)
        {
            return;
        }

        var (clientRelay, hostRelay) = await CreateTcpPairAsync();
        await using var _clientRelay = clientRelay;
        await using var _hostRelay = hostRelay;
        var relayUrl = new Uri("ws://[::1]:1");

        var hostTask = Task.Run(() => P2PNegotiator.TryUpgradeAsync(
            hostRelay,
            isHost: true,
            relayUrl,
            reflector.Port,
            TimeSpan.FromSeconds(3),
            CancellationToken.None));
        var controllerTask = Task.Run(() => P2PNegotiator.TryUpgradeAsync(
            clientRelay,
            isHost: false,
            relayUrl,
            reflector.Port,
            TimeSpan.FromSeconds(3),
            CancellationToken.None));
        var results = await Task.WhenAll(hostTask, controllerTask).WaitAsync(TimeSpan.FromSeconds(8));

        Assert.True(results[0].Upgraded);
        Assert.True(results[1].Upgraded);
        Assert.Equal(TransportKind.DirectUdp, results[0].Transport.Kind);
        Assert.Equal(TransportKind.DirectUdp, results[1].Transport.Kind);
        Assert.True(reflector.ClientPorts.Count >= 2, $"Expected multiple IPv6 candidate ports, saw {reflector.ClientPorts.Count}.");
        var hostUdp = Assert.IsType<UdpTransport>(Assert.IsType<FailoverTransport>(results[0].Transport).PrimaryTransport);
        Assert.Equal(AddressFamily.InterNetworkV6, hostUdp.RemoteEndPoint.AddressFamily);

        await results[1].Transport.SendTextAsync("ipv6-p2p");
        var frame = Assert.IsType<TransportFrame.Text>(
            await results[0].Transport.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("ipv6-p2p", frame.Value);
        await results[0].Transport.DisposeAsync();
        await results[1].Transport.DisposeAsync();
    }

    [Fact]
    public async Task PeerAbortDuringOffer_EchoesAbortAndLeavesRelayChannelClean()
    {
        var (client, server) = await CreateTcpPairAsync();
        await using var _client = client;
        await using var _server = server;

        var peerTask = Task.Run(async () =>
        {
            var offer = Assert.IsType<TransportFrame.Text>(await server.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.StartsWith("drishti-p2p:", offer.Value, StringComparison.Ordinal);
            await server.SendTextAsync("drishti-p2p:{\"type\":\"abort\"}");
            var echo = Assert.IsType<TransportFrame.Text>(await server.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Contains("\"type\":\"abort\"", echo.Value, StringComparison.Ordinal);
            await server.SendTextAsync("after-offer-abort");
        });

        var result = await P2PNegotiator.TryUpgradeAsync(
            client,
            isHost: true,
            new Uri("ws://127.0.0.1:1"),
            udpReflectorPort: 1,
            TimeSpan.FromMilliseconds(500),
            CancellationToken.None);

        Assert.False(result.Upgraded);
        await peerTask.WaitAsync(TimeSpan.FromSeconds(5));
        var after = Assert.IsType<TransportFrame.Text>(await result.Transport.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("after-offer-abort", after.Value);
        await result.Transport.DisposeAsync();
    }
}

