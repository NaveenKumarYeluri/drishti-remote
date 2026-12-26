using System.Net;
using System.Net.Sockets;
using DrishtiRemote.Core.Transport;

namespace DrishtiRemote.Tests.Transport;

public class P2PNegotiatorTests
{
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
        var after = Assert.IsType<TransportFrame.Text>(await result.Transport.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal("after-abort", after.Value);
        await result.Transport.DisposeAsync();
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
        var after = Assert.IsType<TransportFrame.Text>(await result.Transport.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal("after-offer-abort", after.Value);
        await result.Transport.DisposeAsync();
    }
}
