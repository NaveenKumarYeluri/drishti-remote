using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using DrishtiRemote.Core.Protocol;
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
