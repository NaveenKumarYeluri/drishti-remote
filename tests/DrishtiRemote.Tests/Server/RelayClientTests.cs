using System.Security.Cryptography;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Session;
using DrishtiRemote.Core.Transport;

namespace DrishtiRemote.Tests.Server;

public class RelayClientTests : IClassFixture<RelayServerFixture>
{
    private readonly RelayServerFixture _fixture;

    private readonly Uri _hostUrl;
    private readonly Uri _controlUrl;

    public RelayClientTests(RelayServerFixture fixture)
    {
        _fixture = fixture;
        _hostUrl = new(_fixture.WsUrl("/ws/host"));
        _controlUrl = new(_fixture.WsUrl("/ws/control"));
    }

    private Uri HostUrl => _hostUrl;

    private Uri ControlUrl => _controlUrl;

    private static string NewDeviceId() => Random.Shared.Next(100000000, 999999999).ToString();

    [Fact]
    public async Task HostAndController_CompleteEncryptedSessionOverRelay()
    {
        const string otp = "ABCD-2345";
        var hostId = NewDeviceId();
        var opened = new TaskCompletionSource<RelaySessionTransport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hostSessionCompletion = new TaskCompletionSource<SecureSession>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var hostClient = new RelayClient(HostUrl, RelayClientRole.Host, hostId, "Relay Host", "windows", "0.1.0");
        hostClient.SessionOpened += transport =>
        {
            opened.TrySetResult(transport);
            _ = Task.Run(async () =>
            {
                try
                {
                    var hostResult = await SessionHandshake.AcceptAsHostAsync(
                        transport,
                        new HostAuthOptions { AllowAttended = true, OneTimeCodeProvider = () => otp },
                        (_, _) => Task.FromResult(true),
                        approvalTimeout: TimeSpan.FromSeconds(5));
                    if (hostResult.Success)
                    {
                        hostSessionCompletion.TrySetResult(hostResult.Session!);
                    }
                    else
                    {
                        hostSessionCompletion.TrySetException(new InvalidOperationException(hostResult.ErrorMessage));
                    }
                }
                catch (Exception ex)
                {
                    hostSessionCompletion.TrySetException(ex);
                }
            });
        };

        await hostClient.ConnectAndRegisterAsync();
        Assert.True(hostClient.IsConnected);

        await using var controllerClient = new RelayClient(ControlUrl, RelayClientRole.Controller);
        await controllerClient.ConnectAsync();
        var transport = await controllerClient.OpenSessionAsync(hostId, "Relay Controller");

        Assert.Equal(TransportKind.Relay, transport.Kind);
        Assert.Equal("Relay Host", transport.HostName);
        Assert.False(transport.IsHostSide);

        var controllerResult = await SessionHandshake.ConnectAsControllerAsync(transport, otp, ControlTypes.AuthCode, "Relay Controller", approvalTimeout: TimeSpan.FromSeconds(5));
        Assert.True(controllerResult.Success, controllerResult.ErrorMessage);

        await using var controllerSession = controllerResult.Session!;
        var hostTransport = await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(hostTransport.IsHostSide);
        Assert.Equal("Relay Controller", hostTransport.ControllerName);

        await using var hostSession = await hostSessionCompletion.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await controllerSession.SendControlAsync(new ControlMessage { Type = ControlTypes.Hello, Name = "controller-app", Version = "0.1.0" });
        var hello = Assert.IsType<SessionPacket.Control>(await hostSession.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(ControlTypes.Hello, hello.Message.Type);
        Assert.Equal("controller-app", hello.Message.Name);

        await hostSession.SendControlAsync(new ControlMessage
        {
            Type = ControlTypes.SessionInfo,
            HostName = "Relay Host",
            ProtocolVersion = 1,
            Displays = [new DisplayInfo { Index = 0, Width = 1920, Height = 1080, Primary = true }],
        });
        var info = Assert.IsType<SessionPacket.Control>(await controllerSession.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("Relay Host", info.Message.HostName);
        Assert.Single(info.Message.Displays!);

        var jpeg = RandomNumberGenerator.GetBytes(40_000);
        var frame = new VideoFramePacket { Width = 640, Height = 360, FrameId = 7, TimestampMs = 1234, Data = jpeg };
        await hostSession.SendVideoFrameAsync(frame);
        var video = Assert.IsType<SessionPacket.Video>(await controllerSession.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(640, video.Frame.Width);
        Assert.Equal(7, video.Frame.FrameId);
        Assert.Equal(jpeg, video.Frame.Data);

        // Closing the relayed session lets the host's receive loop end cleanly.
        await controllerSession.DisposeAsync();
        SessionPacket? trailing;
        do
        {
            trailing = await hostSession.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        while (trailing is not null);

        Assert.Null(trailing);
    }

    [Fact]
    public async Task ConnectAndRegister_DuplicateId_ThrowsIdTaken()
    {
        var hostId = NewDeviceId();
        await using var first = new RelayClient(HostUrl, RelayClientRole.Host, hostId, "First");
        await first.ConnectAndRegisterAsync();

        await using var second = new RelayClient(HostUrl, RelayClientRole.Host, hostId, "Second");
        var ex = await Assert.ThrowsAsync<RelayException>(() => second.ConnectAndRegisterAsync());
        Assert.Equal("id_taken", ex.Code);
    }

    [Fact]
    public async Task OpenSession_OfflineTarget_ThrowsOffline()
    {
        await using var controller = new RelayClient(ControlUrl, RelayClientRole.Controller);
        await controller.ConnectAsync();

        var ex = await Assert.ThrowsAsync<RelayException>(() => controller.OpenSessionAsync("999999999", "C"));
        Assert.Equal("offline", ex.Code);
    }

    [Fact]
    public async Task ControllerDisconnect_EndsHostTransportReceive()
    {
        var hostId = NewDeviceId();
        var opened = new TaskCompletionSource<RelaySessionTransport>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var hostClient = new RelayClient(HostUrl, RelayClientRole.Host, hostId, "Host");
        hostClient.SessionOpened += t => opened.TrySetResult(t);
        await hostClient.ConnectAndRegisterAsync();

        var controller = new RelayClient(ControlUrl, RelayClientRole.Controller);
        await controller.ConnectAsync();
        await controller.OpenSessionAsync(hostId, "Leaving Controller");
        var hostTransport = await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await controller.DisposeAsync();

        Assert.Null(await hostTransport.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(hostTransport.IsClosed);
    }

    [Fact]
    public async Task HostAndController_ConnectThroughHttpProxy()
    {
        await using var proxy = new LocalHttpConnectProxy();
        var hostId = NewDeviceId();
        var opened = new TaskCompletionSource<RelaySessionTransport>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var hostClient = new RelayClient(HostUrl, RelayClientRole.Host, hostId, "Proxy Host", "windows", "0.1.0", proxyUrl: proxy.Url);
        hostClient.SessionOpened += transport => opened.TrySetResult(transport);
        await hostClient.ConnectAndRegisterAsync();
        Assert.True(hostClient.IsConnected);

        await using var controllerClient = new RelayClient(ControlUrl, RelayClientRole.Controller, proxyUrl: proxy.Url);
        await controllerClient.ConnectAsync();
        await using var transport = await controllerClient.OpenSessionAsync(hostId, "Proxy Controller");

        var hostTransport = await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(TransportKind.Relay, transport.Kind);
        Assert.True(proxy.TunnelCount >= 2, $"Expected both clients to use the proxy, got {proxy.TunnelCount} tunnels.");

        await transport.SendTextAsync("through-proxy");
        var received = await hostTransport.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var text = Assert.IsType<TransportFrame.Text>(received);
        Assert.Equal("through-proxy", text.Value);

        await hostTransport.DisposeAsync();
    }

    [Fact]
    public async Task HostConnectionLoss_RaisesConnectionClosedAndEndsTransport()
    {
        var hostId = NewDeviceId();
        var closed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opened = new TaskCompletionSource<RelaySessionTransport>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var hostClient = new RelayClient(HostUrl, RelayClientRole.Host, hostId, "Host");
        hostClient.ConnectionClosed += reason => closed.TrySetResult(reason);
        hostClient.SessionOpened += t => opened.TrySetResult(t);
        await hostClient.ConnectAndRegisterAsync();

        await using var controller = new RelayClient(ControlUrl, RelayClientRole.Controller);
        await controller.ConnectAsync();
        await controller.OpenSessionAsync(hostId, "C");
        var hostTransport = await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await hostClient.DisposeAsync();

        Assert.False(hostClient.IsConnected);
        var closeReason = await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(string.IsNullOrWhiteSpace(closeReason));
        Assert.Null(await hostTransport.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task WrongRoleOperations_ThrowInvalidOperation()
    {
        await using var controller = new RelayClient(ControlUrl, RelayClientRole.Controller);
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.ConnectAndRegisterAsync());

        await using var host = new RelayClient(HostUrl, RelayClientRole.Host, NewDeviceId(), "Host");
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.ConnectAsync());
    }
}
