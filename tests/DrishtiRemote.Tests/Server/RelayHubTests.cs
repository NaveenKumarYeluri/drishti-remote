using System.Net;
using System.Net.Http.Json;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Tests.Server;

namespace DrishtiRemote.Tests.Server;

public class RelayHubTests : IClassFixture<RelayServerFixture>
{
    private const string HostId = "123456789";
    private readonly RelayServerFixture _fixture;

    public RelayHubTests(RelayServerFixture fixture)
    {
        _fixture = fixture;
    }

    private async Task<(TestWsClient Host, TestWsClient Controller, Guid SessionId)> CreateSessionAsync(string hostName = "Host PC")
    {
        var hostId = Random.Shared.Next(100000000, 999999999).ToString();
        var host = new TestWsClient();
        await host.ConnectAsync(_fixture.WsUrl("/ws/host"));
        await host.SendJsonAsync(new SignalMessage { Type = SignalTypes.Register, DeviceId = hostId, Name = hostName, Platform = "windows", Version = "0.1.0" });
        var registered = await host.ReceiveSignalAsync(SignalTypes.Registered);
        Assert.Equal(hostId, registered.DeviceId);

        var controller = new TestWsClient();
        await controller.ConnectAsync(_fixture.WsUrl("/ws/control"));
        await controller.SendJsonAsync(new SignalMessage { Type = SignalTypes.Connect, RequestId = "req-1", TargetId = hostId, ControllerName = "Test Controller" });

        var created = await controller.ReceiveSignalAsync(SignalTypes.SessionCreated);
        Assert.Equal("req-1", created.RequestId);
        Assert.Equal(hostName, created.HostName);
        var incoming = await host.ReceiveSignalAsync(SignalTypes.Incoming);
        Assert.Equal("Test Controller", incoming.ControllerName);
        Assert.Equal(created.SessionId, incoming.SessionId);

        return (host, controller, Guid.Parse(created.SessionId!));
    }

    [Fact]
    public async Task HealthAndInfoEndpoints_ReportOnlineHosts()
    {
        var hostId = Random.Shared.Next(100000000, 999999999).ToString();
        await using var host = new TestWsClient();
        await host.ConnectAsync(_fixture.WsUrl("/ws/host"));
        await host.SendJsonAsync(new SignalMessage { Type = SignalTypes.Register, DeviceId = hostId, Name = "Health Host", Platform = "windows", Version = "0.1.0" });
        await host.ReceiveSignalAsync(SignalTypes.Registered);

        using var http = new HttpClient();
        var health = await http.GetFromJsonAsync<Dictionary<string, object>>($"{_fixture.HttpUrl}/healthz");
        Assert.NotNull(health);
        Assert.Equal("ok", health!["status"].ToString());

        var info = await http.GetFromJsonAsync<SignalMessage>($"{_fixture.HttpUrl}/api/info");
        Assert.NotNull(info);
        Assert.Equal(SignalTypes.Info, info!.Type);
        Assert.True(info.OnlineHosts >= 1);
    }

    [Fact]
    public async Task BrandAssets_AreServed()
    {
        using var http = new HttpClient();
        var svgResponse = await http.GetAsync($"{_fixture.HttpUrl}/favicon.svg");
        Assert.Equal(HttpStatusCode.OK, svgResponse.StatusCode);
        Assert.Equal("image/svg+xml", svgResponse.Content.Headers.ContentType?.MediaType);
        var svg = await svgResponse.Content.ReadAsStringAsync();
        Assert.Contains("<svg", svg, StringComparison.Ordinal);

        var icoResponse = await http.GetAsync($"{_fixture.HttpUrl}/favicon.ico");
        Assert.Equal(HttpStatusCode.OK, icoResponse.StatusCode);
        Assert.Equal("image/x-icon", icoResponse.Content.Headers.ContentType?.MediaType);
        var ico = await icoResponse.Content.ReadAsByteArrayAsync();
        Assert.True(ico.Length > 6);
        Assert.Equal(new byte[] { 0, 0, 1, 0 }, ico.Take(4).ToArray());

        var landing = await http.GetStringAsync($"{_fixture.HttpUrl}/");
        Assert.Contains("/favicon.svg", landing, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Register_DuplicateDeviceId_IsRejected()
    {
        var hostId = Random.Shared.Next(100000000, 999999999).ToString();
        await using var first = new TestWsClient();
        await first.ConnectAsync(_fixture.WsUrl("/ws/host"));
        await first.SendJsonAsync(new SignalMessage { Type = SignalTypes.Register, DeviceId = hostId, Name = "First" });
        await first.ReceiveSignalAsync(SignalTypes.Registered);

        await using var second = new TestWsClient();
        await second.ConnectAsync(_fixture.WsUrl("/ws/host"));
        await second.SendJsonAsync(new SignalMessage { Type = SignalTypes.Register, DeviceId = hostId, Name = "Second" });
        var failed = await second.ReceiveSignalAsync(SignalTypes.RegisterFailed);
        Assert.Equal(SignalTypes.ErrIdTaken, failed.Code);
    }

    [Fact]
    public async Task Register_InvalidDeviceId_IsRejected()
    {
        await using var client = new TestWsClient();
        await client.ConnectAsync(_fixture.WsUrl("/ws/host"));
        await client.SendJsonAsync(new SignalMessage { Type = SignalTypes.Register, DeviceId = "abc", Name = "Bad" });

        var error = await client.ReceiveSignalAsync(SignalTypes.Error);
        Assert.Equal(SignalTypes.ErrInvalidRequest, error.Code);
    }

    [Fact]
    public async Task Connect_OfflineTarget_ReturnsConnectFailed()
    {
        await using var controller = new TestWsClient();
        await controller.ConnectAsync(_fixture.WsUrl("/ws/control"));
        await controller.SendJsonAsync(new SignalMessage { Type = SignalTypes.Connect, RequestId = "req-offline", TargetId = "999999999", ControllerName = "C" });

        var failed = await controller.ReceiveSignalAsync(SignalTypes.ConnectFailed);
        Assert.Equal("req-offline", failed.RequestId);
        Assert.Equal(SignalTypes.ErrOffline, failed.Code);
    }

    [Fact]
    public async Task Relay_TextAndBinary_AreForwardedBetweenPairedPeers()
    {
        var (host, controller, sid) = await CreateSessionAsync();
        await using var _h = host;
        await using var _c = controller;

        // Text relay controller -> host
        await controller.SendJsonAsync(new SignalMessage { Type = SignalTypes.Relay, SessionId = sid.ToString("N"), Data = "Y29udHJvbGxlci10ZXh0" });
        var hostRelay = await host.ReceiveSignalAsync(SignalTypes.Relay);
        Assert.Equal(SignalTypes.FromController, hostRelay.From);
        Assert.Equal("Y29udHJvbGxlci10ZXh0", hostRelay.Data);
        Assert.Equal(sid.ToString("N"), hostRelay.SessionId);

        // Text relay host -> controller
        await host.SendJsonAsync(new SignalMessage { Type = SignalTypes.Relay, SessionId = sid.ToString("N"), Data = "aG9zdC10ZXh0" });
        var controllerRelay = await controller.ReceiveSignalAsync(SignalTypes.Relay);
        Assert.Equal(SignalTypes.FromHost, controllerRelay.From);
        Assert.Equal("aG9zdC10ZXh0", controllerRelay.Data);

        // Binary relay controller -> host
        var payload = new byte[5000];
        Random.Shared.NextBytes(payload);
        var frame = RelayFraming.Wrap(sid, payload);
        await controller.SendBinaryAsync(frame);
        Assert.Equal(frame, await host.ReceiveBinaryAsync());

        // Binary relay host -> controller
        var backPayload = new byte[2500];
        Random.Shared.NextBytes(backPayload);
        var backFrame = RelayFraming.Wrap(sid, backPayload);
        await host.SendBinaryAsync(backFrame);
        Assert.Equal(backFrame, await controller.ReceiveBinaryAsync());
    }

    [Fact]
    public async Task Relay_UnauthorizedThirdParty_IsRejectedAndNotForwarded()
    {
        var (host, controller, sid) = await CreateSessionAsync();
        await using var _h = host;
        await using var _c = controller;

        await using var attacker = new TestWsClient();
        await attacker.ConnectAsync(_fixture.WsUrl("/ws/control"));

        await attacker.SendJsonAsync(new SignalMessage { Type = SignalTypes.Relay, SessionId = sid.ToString("N"), Data = "YXR0YWNr" });
        var error = await attacker.ReceiveSignalAsync(SignalTypes.Error);
        Assert.Equal(SignalTypes.ErrForbidden, error.Code);

        // Binary injection attempt: silently dropped by the hub.
        await attacker.SendBinaryAsync(RelayFraming.Wrap(sid, new byte[] { 1, 2, 3 }));

        // The legitimate pair must not receive the attacker's frames.
        await Assert.ThrowsAsync<TimeoutException>(() => host.ReceiveAsync(400));
        await Assert.ThrowsAsync<TimeoutException>(() => controller.ReceiveAsync(250));

        // The legitimate channel still works afterwards.
        await controller.SendJsonAsync(new SignalMessage { Type = SignalTypes.Relay, SessionId = sid.ToString("N"), Data = "bGVnaXQ=" });
        var relay = await host.ReceiveSignalAsync(SignalTypes.Relay);
        Assert.Equal("bGVnaXQ=", relay.Data);
    }

    [Fact]
    public async Task CloseSession_NotifiesPeer()
    {
        var (host, controller, sid) = await CreateSessionAsync();
        await using var _h = host;
        await using var _c = controller;

        await controller.SendJsonAsync(new SignalMessage { Type = SignalTypes.CloseSession, SessionId = sid.ToString("N"), Reason = "done" });
        var peerLeft = await host.ReceiveSignalAsync(SignalTypes.PeerLeft);
        Assert.Equal(sid.ToString("N"), peerLeft.SessionId);
        Assert.Equal("done", peerLeft.Reason);

        // Host can no longer relay to the closed session.
        await host.SendJsonAsync(new SignalMessage { Type = SignalTypes.Relay, SessionId = sid.ToString("N"), Data = "eA==" });
        var error = await host.ReceiveSignalAsync(SignalTypes.Error);
        Assert.Equal(SignalTypes.ErrSessionNotFound, error.Code);
    }

    [Fact]
    public async Task ControllerDisconnect_NotifiesHostWithPeerLeft()
    {
        var (host, controller, sid) = await CreateSessionAsync();
        await using var _h = host;

        await controller.DisposeAsync();

        var peerLeft = await host.ReceiveSignalAsync(SignalTypes.PeerLeft);
        Assert.Equal(sid.ToString("N"), peerLeft.SessionId);
        Assert.Equal("controller_disconnected", peerLeft.Reason);
    }

    [Fact]
    public async Task HostDisconnect_NotifiesControllerWithPeerLeft()
    {
        var (host, controller, sid) = await CreateSessionAsync();
        await using var _c = controller;

        await host.DisposeAsync();

        var peerLeft = await controller.ReceiveSignalAsync(SignalTypes.PeerLeft);
        Assert.Equal(sid.ToString("N"), peerLeft.SessionId);
        Assert.Equal("host_disconnected", peerLeft.Reason);
    }
}
