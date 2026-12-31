using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Services;
using DrishtiRemote.Core.Storage;
using DrishtiRemote.Core.Transport;
using DrishtiRemote.Tests.Server;

namespace DrishtiRemote.Tests.Services;

public class P2PIntegrationTests
{
    private static HostOptions BaseOptions(int port, string hostId, string relayUrl, bool enableP2P) => new()
    {
        DeviceId = hostId,
        DisplayName = "P2P Host",
        ListenAddress = IPAddress.Loopback,
        DirectPort = port,
        EnableRelay = true,
        EnableDirectListener = false,
        EnableLanDiscovery = false,
        EnableP2P = enableP2P,
        P2PTimeout = TimeSpan.FromSeconds(2),
        RelayUrl = relayUrl,
        AllowIncoming = true,
        AllowAttended = true,
        DefaultJpegQuality = 70,
        DefaultMaxFps = 10,
        DefaultScale = 1.0,
        ApprovalTimeout = TimeSpan.FromSeconds(5),
        CodeRotationInterval = TimeSpan.FromMinutes(10),
    };

    private static async Task<(HostService Host, ControllerService Controller, ControllerConnectResult Result, ConcurrentQueue<VideoFramePacket> Frames)> ConnectRelayAsync(
        RelayServerFixture fixture,
        bool hostP2P,
        bool controllerP2P)
    {
        var hostId = Random.Shared.Next(100000000, 999999999).ToString();
        var options = BaseOptions(TestPorts.GetFreeTcpPort(), hostId, fixture.WsUrl(string.Empty), hostP2P);
        var host = new HostService(new FakeScreenCapture(), new FakeInputSink(), new FakeClipboard { Text = "p2p host" });
        host.ConsentRequested += prompt => prompt.Allow();
        await host.StartAsync(options);
        await TestPorts.WaitUntilAsync(() => host.Status.RelayState == RelayConnectionState.Online, 8000, "host registered on relay");

        var controller = new ControllerService();
        var frames = new ConcurrentQueue<VideoFramePacket>();
        controller.VideoFrameReceived += frames.Enqueue;
        var result = await controller.ConnectAsync(new ControllerConnectRequest
        {
            Mode = ConnectionMode.Relay,
            Target = hostId,
            Secret = host.CurrentCode,
            AuthMode = ControlTypes.AuthCode,
            ControllerName = "P2P Controller",
            RelayUrl = fixture.WsUrl(string.Empty),
            EnableP2P = controllerP2P,
            P2PTimeout = TimeSpan.FromSeconds(2),
        });
        return (host, controller, result, frames);
    }

    [Fact]
    public async Task RelaySession_WithUdpHolePunching_UpgradesToDirectUdp()
    {
        await using var fixture = new RelayServerFixture(enableUdp: true);
        await fixture.InitializeAsync();
        var (host, controller, result, frames) = await ConnectRelayAsync(fixture, hostP2P: true, controllerP2P: true);
        await using var _host = host;
        await using var _controller = controller;

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(TransportKind.DirectUdp, result.Info!.TransportKind);
        Assert.Equal(ConnectionMode.Relay, result.Info.Mode);

        await TestPorts.WaitUntilAsync(() => host.Status.Sessions.Count == 1, what: "P2P session in host status");
        var session = host.Status.Sessions[0];
        Assert.Equal(TransportKind.DirectUdp, session.TransportKind);
        Assert.Equal("Direct P2P", session.TransportLabel);
        Assert.Contains("Direct P2P", session.Subtitle);

        // The relay session stays open so a failed direct path can fall back mid-session.
        await TestPorts.WaitUntilAsync(() => fixture.Hub.ActiveSessions == 1, what: "relay session retained for P2P failover");

        // Session traffic flows over the direct UDP transport.
        await TestPorts.WaitUntilAsync(() => !frames.IsEmpty, what: "video frame received over UDP P2P");
        Assert.Equal(320, frames.First().Width);

        var controls = new ConcurrentQueue<ControlMessage>();
        controller.ControlReceived += message => controls.Enqueue(message);
        Assert.True(await controller.PingAsync(7));
        await TestPorts.WaitUntilAsync(() => controls.Any(c => c.Type == ControlTypes.Pong), what: "pong over UDP P2P");

        await controller.DisconnectAsync();
        await TestPorts.WaitUntilAsync(() => host.Status.Sessions.Count == 0, what: "P2P session removed");
        Assert.Equal(RelayConnectionState.Online, host.Status.RelayState);
        await TestPorts.WaitUntilAsync(() => fixture.Hub.ActiveSessions == 0, what: "retained relay session closed at teardown");
    }

    [Fact]
    public async Task RelaySession_WhenHostDisablesP2P_StaysRelayed()
    {
        await using var fixture = new RelayServerFixture(enableUdp: true);
        await fixture.InitializeAsync();
        var (host, controller, result, _) = await ConnectRelayAsync(fixture, hostP2P: false, controllerP2P: true);
        await using var _host = host;
        await using var _controller = controller;

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(TransportKind.Relay, result.Info!.TransportKind);
        await TestPorts.WaitUntilAsync(() => host.Status.Sessions.Count == 1, what: "relay session in status");
        Assert.Equal("Relay", host.Status.Sessions[0].TransportLabel);
        Assert.Equal(TransportKind.Relay, host.Status.Sessions[0].TransportKind);
        Assert.Equal(1, fixture.Hub.ActiveSessions);
    }

    [Fact]
    public async Task RelaySession_HistoryRecordsDirectP2PMode()
    {
        await using var fixture = new RelayServerFixture(enableUdp: true);
        await fixture.InitializeAsync();
        var (host, controller, result, _) = await ConnectRelayAsync(fixture, hostP2P: true, controllerP2P: true);
        await using var _host = host;
        await using var _controller = controller;
        Assert.True(result.Success, result.ErrorMessage);

        var history = new ConcurrentQueue<SessionHistoryEntry>();
        host.HistoryRecorded += entry => history.Enqueue(entry);
        await controller.DisconnectAsync();
        await TestPorts.WaitUntilAsync(() => !history.IsEmpty, what: "incoming history recorded");
        var entry = history.First();
        Assert.Equal("p2p", entry.Mode);
        Assert.Equal("completed", entry.Outcome);
    }

    [Fact]
    public async Task RelaySession_WhenControllerDisablesP2P_StaysRelayed()
    {
        await using var fixture = new RelayServerFixture(enableUdp: true);
        await fixture.InitializeAsync();
        var (host, controller, result, _) = await ConnectRelayAsync(fixture, hostP2P: true, controllerP2P: false);
        await using var _host = host;
        await using var _controller = controller;

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(TransportKind.Relay, result.Info!.TransportKind);
        await TestPorts.WaitUntilAsync(() => host.Status.Sessions.Count == 1, what: "relay session in status");
        Assert.Equal("Relay", host.Status.Sessions[0].TransportLabel);
    }

    [Fact]
    public async Task RelaySession_WhenServerHasNoUdpReflector_StaysRelayed()
    {
        await using var fixture = new RelayServerFixture(enableUdp: false);
        await fixture.InitializeAsync();
        var (host, controller, result, _) = await ConnectRelayAsync(fixture, hostP2P: true, controllerP2P: true);
        await using var _host = host;
        await using var _controller = controller;

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(TransportKind.Relay, result.Info!.TransportKind);
        await TestPorts.WaitUntilAsync(() => host.Status.Sessions.Count == 1, what: "relay session in status");
        Assert.Equal("Relay", host.Status.Sessions[0].TransportLabel);
    }

    [Fact]
    public void HostOptions_FromSettings_MapsEnableP2P()
    {
        var settings = AppSettings.CreateDefault();
        Assert.True(settings.EnableP2P);
        Assert.True(HostOptions.FromSettings(settings).EnableP2P);

        settings.EnableP2P = false;
        Assert.False(HostOptions.FromSettings(settings).EnableP2P);
    }
}
