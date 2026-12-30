using System.Net;
using System.Net.Sockets;
using System.Reflection;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Security;
using DrishtiRemote.Core.Services;
using DrishtiRemote.Core.Session;
using DrishtiRemote.Core.Transport;

namespace DrishtiRemote.Tests.Services;

public class ControllerDisconnectTests
{
    [Fact]
    public async Task DisconnectAsync_SendsGracefulDisconnectControlBeforeClosingTransport()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var clientTask = TcpTransport.ConnectAsync("127.0.0.1", port);
            var accepted = await listener.AcceptTcpClientAsync();
            await using var hostTransport = TcpTransport.FromConnectedClient(accepted);
            await using var clientTransport = await clientTask;

            var c2h = new byte[32];
            var h2c = new byte[32];
            Array.Fill(c2h, (byte)1);
            Array.Fill(h2c, (byte)2);
            var (controllerChannel, hostChannel) = SecureChannel.CreatePair(c2h, h2c);
            await using var hostSession = new SecureSession(hostTransport, hostChannel);
            var controllerSession = new SecureSession(clientTransport, controllerChannel);

            await using var controller = new ControllerService();
            var closed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            controller.Closed += reason => closed.TrySetResult(reason);
            typeof(ControllerService)
                .GetField("_session", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(controller, controllerSession);

            await controller.DisconnectAsync();

            var packet = await hostSession.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(3));
            var control = Assert.IsType<SessionPacket.Control>(packet);
            Assert.Equal(ControlTypes.Disconnect, control.Message.Type);
            Assert.Equal("disconnect", control.Message.Reason);
            Assert.Equal("disconnected", await closed.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Null(await hostSession.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(3)));
        }
        finally
        {
            listener.Stop();
        }
    }
}
