using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Server;
using DrishtiRemote.Tests.Server;

namespace DrishtiRemote.Tests.Server;

public class UdpReflectionAndP2PSignalingTests
{
    [Fact]
    public async Task Reflector_ReportsObservedEndpointAndIgnoresMalformedRequests()
    {
        await using var fixture = new RelayServerFixture(enableUdp: true);
        await fixture.InitializeAsync();
        Assert.True(fixture.UdpPort > 0);

        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var local = (IPEndPoint)client.Client.LocalEndPoint!;
        var server = new IPEndPoint(IPAddress.Loopback, fixture.UdpPort);

        // Malformed datagram must be ignored.
        await client.SendAsync(new byte[] { 1, 2, 3 }, server);

        var nonce = new byte[UdpReflection.NonceSize];
        new Random(11).NextBytes(nonce);
        await client.SendAsync(UdpReflection.BuildRequest(nonce), server);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (true)
        {
            var result = await client.ReceiveAsync(cts.Token);
            if (UdpReflection.TryParseResponse(result.Buffer, nonce, out var observed))
            {
                Assert.NotNull(observed);
                Assert.Equal(IPAddress.Loopback, observed!.Address);
                Assert.Equal(local.Port, observed.Port);
                break;
            }
        }

        using var http = new HttpClient();
        var info = await http.GetFromJsonAsync<SignalMessage>($"{fixture.HttpUrl}/api/info");
        Assert.Equal(fixture.UdpPort, info!.UdpPort);
        var health = await http.GetFromJsonAsync<Dictionary<string, JsonElement>>($"{fixture.HttpUrl}/healthz");
        Assert.Equal(fixture.UdpPort, health!["udpPort"].GetInt32());
    }

    [Fact]
    public async Task Reflector_DualStackReportsObservedIPv6AndIPv4Endpoints()
    {
        using var reflector = new RelayUdpReflector(IPAddress.Any, 0);
        if (!reflector.SupportsIPv6)
        {
            return;
        }

        Assert.True(reflector.SupportsIPv4);
        Assert.True(reflector.SupportsIPv6);

        using var ipv6 = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
        ipv6.DualMode = false;
        ipv6.Bind(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        var ipv6Local = (IPEndPoint)ipv6.LocalEndPoint!;
        var nonce6 = new byte[UdpReflection.NonceSize];
        new Random(17).NextBytes(nonce6);
        var server6 = new IPEndPoint(IPAddress.IPv6Loopback, reflector.Port);
        await ipv6.SendToAsync(UdpReflection.BuildRequest(nonce6), SocketFlags.None, server6);

        var buffer = new byte[512];
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
        {
            while (true)
            {
                EndPoint remote = new IPEndPoint(IPAddress.IPv6Any, 0);
                var received = await ipv6.ReceiveFromAsync(buffer, SocketFlags.None, remote, cts.Token);
                if (UdpReflection.TryParseResponse(buffer.AsSpan(0, received.ReceivedBytes), nonce6, out var observed))
                {
                    Assert.NotNull(observed);
                    Assert.Equal(IPAddress.IPv6Loopback, observed!.Address);
                    Assert.Equal(ipv6Local.Port, observed.Port);
                    break;
                }
            }
        }

        using var ipv4 = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var ipv4Local = (IPEndPoint)ipv4.Client.LocalEndPoint!;
        var nonce4 = new byte[UdpReflection.NonceSize];
        new Random(19).NextBytes(nonce4);
        var server4 = new IPEndPoint(IPAddress.Loopback, reflector.Port);
        await ipv4.SendAsync(UdpReflection.BuildRequest(nonce4), server4);
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
        {
            while (true)
            {
                var received = await ipv4.ReceiveAsync(cts.Token);
                if (UdpReflection.TryParseResponse(received.Buffer, nonce4, out var observed))
                {
                    Assert.NotNull(observed);
                    Assert.Equal(IPAddress.Loopback, observed!.Address);
                    Assert.Equal(ipv4Local.Port, observed.Port);
                    break;
                }
            }
        }
    }

    [Fact]
    public async Task Signaling_AdvertisesP2PWhenBothPeersAndReflectorSupportIt()
    {
        await using var fixture = new RelayServerFixture(enableUdp: true);
        await fixture.InitializeAsync();

        var hostId = Random.Shared.Next(100000000, 999999999).ToString();
        await using var host = new TestWsClient();
        await host.ConnectAsync(fixture.WsUrl("/ws/host"));
        await host.SendJsonAsync(new SignalMessage
        {
            Type = SignalTypes.Register,
            DeviceId = hostId,
            Name = "P2P Host",
            SupportsP2P = true,
        });
        var registered = await host.ReceiveSignalAsync(SignalTypes.Registered);
        Assert.Equal(fixture.UdpPort, registered.UdpPort);

        await using var controller = new TestWsClient();
        await controller.ConnectAsync(fixture.WsUrl("/ws/control"));
        await controller.SendJsonAsync(new SignalMessage
        {
            Type = SignalTypes.Connect,
            RequestId = "req-p2p",
            TargetId = hostId,
            ControllerName = "P2P Controller",
            SupportsP2P = true,
        });
        var created = await controller.ReceiveSignalAsync(SignalTypes.SessionCreated);
        var incoming = await host.ReceiveSignalAsync(SignalTypes.Incoming);
        Assert.True(created.P2P);
        Assert.Equal(fixture.UdpPort, created.UdpPort);
        Assert.True(incoming.P2P);
        Assert.Equal(fixture.UdpPort, incoming.UdpPort);
    }

    [Fact]
    public async Task Signaling_DisablesP2PWhenEitherPeerOrReflectorLacksSupport()
    {
        await using var fixture = new RelayServerFixture(enableUdp: true);
        await fixture.InitializeAsync();

        // Host does not advertise P2P support.
        var hostId = Random.Shared.Next(100000000, 999999999).ToString();
        await using var host = new TestWsClient();
        await host.ConnectAsync(fixture.WsUrl("/ws/host"));
        await host.SendJsonAsync(new SignalMessage { Type = SignalTypes.Register, DeviceId = hostId, Name = "Legacy Host" });
        await host.ReceiveSignalAsync(SignalTypes.Registered);

        await using var controller = new TestWsClient();
        await controller.ConnectAsync(fixture.WsUrl("/ws/control"));
        await controller.SendJsonAsync(new SignalMessage
        {
            Type = SignalTypes.Connect,
            RequestId = "req-legacy-host",
            TargetId = hostId,
            ControllerName = "New Controller",
            SupportsP2P = true,
        });
        var created = await controller.ReceiveSignalAsync(SignalTypes.SessionCreated);
        var incoming = await host.ReceiveSignalAsync(SignalTypes.Incoming);
        Assert.False(created.P2P ?? false);
        Assert.False(incoming.P2P ?? false);

        // New host + controller, but reflector disabled.
        await using var noUdpFixture = new RelayServerFixture(enableUdp: false);
        await noUdpFixture.InitializeAsync();
        var hostId2 = Random.Shared.Next(100000000, 999999999).ToString();
        await using var host2 = new TestWsClient();
        await host2.ConnectAsync(noUdpFixture.WsUrl("/ws/host"));
        await host2.SendJsonAsync(new SignalMessage { Type = SignalTypes.Register, DeviceId = hostId2, Name = "Host", SupportsP2P = true });
        await host2.ReceiveSignalAsync(SignalTypes.Registered);

        await using var controller2 = new TestWsClient();
        await controller2.ConnectAsync(noUdpFixture.WsUrl("/ws/control"));
        await controller2.SendJsonAsync(new SignalMessage
        {
            Type = SignalTypes.Connect,
            RequestId = "req-no-udp",
            TargetId = hostId2,
            ControllerName = "Controller",
            SupportsP2P = true,
        });
        var created2 = await controller2.ReceiveSignalAsync(SignalTypes.SessionCreated);
        Assert.False(created2.P2P ?? false);
        Assert.Null(created2.UdpPort);
    }
}
