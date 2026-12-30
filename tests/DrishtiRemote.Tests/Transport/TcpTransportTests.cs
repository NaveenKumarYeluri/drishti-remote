using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using DrishtiRemote.Core.Transport;

namespace DrishtiRemote.Tests.Transport;

public class TcpTransportTests
{
    private static async Task<(TcpTransport Client, TcpTransport Server, TcpListener Listener)> ConnectPairAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var clientTask = TcpTransport.ConnectAsync("127.0.0.1", port);
        var accepted = await listener.AcceptTcpClientAsync();
        var server = TcpTransport.FromConnectedClient(accepted);
        var client = await clientTask;
        return (client, server, listener);
    }

    [Fact]
    public async Task TextFrames_RoundTripInBothDirections()
    {
        var (client, server, listener) = await ConnectPairAsync();
        await using var _c = client;
        await using var _s = server;
        listener.Stop();

        await client.SendTextAsync("नमस्ते Drishti");
        var received = await server.ReceiveAsync();
        var text = Assert.IsType<TransportFrame.Text>(received);
        Assert.Equal("नमस्ते Drishti", text.Value);

        await server.SendTextAsync("{\"t\":\"ok\"}");
        var reply = Assert.IsType<TransportFrame.Text>(await client.ReceiveAsync());
        Assert.Equal("{\"t\":\"ok\"}", reply.Value);
    }

    [Fact]
    public async Task BinaryFrames_LargePayload_RoundTripsIntact()
    {
        var (client, server, listener) = await ConnectPairAsync();
        await using var _c = client;
        await using var _s = server;
        listener.Stop();

        var payload = RandomNumberGenerator.GetBytes(300_000);
        var sendTask = client.SendBinaryAsync(payload);
        var received = await server.ReceiveAsync();
        await sendTask;

        var binary = Assert.IsType<TransportFrame.Binary>(received);
        Assert.Equal(payload, binary.Data);

        await client.CloseAsync();
        Assert.Null(await server.ReceiveAsync());
    }

    [Fact]
    public async Task InterleavedConcurrentSends_ProduceCompleteFrames()
    {
        var (client, server, listener) = await ConnectPairAsync();
        await using var _c = client;
        await using var _s = server;
        listener.Stop();

        var a = RandomNumberGenerator.GetBytes(100_000);
        var b = RandomNumberGenerator.GetBytes(80_000);
        await Task.WhenAll(client.SendBinaryAsync(a), client.SendTextAsync("marker"), client.SendBinaryAsync(b));

        var frame1 = await server.ReceiveAsync();
        var frame2 = await server.ReceiveAsync();
        var frame3 = await server.ReceiveAsync();

        var frames = new[] { frame1, frame2, frame3 };
        Assert.Contains(frames, f => f is TransportFrame.Text t && t.Value == "marker");
        Assert.Contains(frames, f => f is TransportFrame.Binary bin && bin.Data.SequenceEqual(a));
        Assert.Contains(frames, f => f is TransportFrame.Binary bin && bin.Data.SequenceEqual(b));
    }

    [Fact]
    public async Task ReceiveAsync_ReturnsNullAfterPeerCloses()
    {
        var (client, server, listener) = await ConnectPairAsync();
        listener.Stop();

        await client.CloseAsync();
        await using var _c = client;
        await using var _s = server;

        Assert.Null(await server.ReceiveAsync());
    }

    [Fact]
    public async Task SendBinaryAsync_AfterClose_Throws()
    {
        var (client, server, listener) = await ConnectPairAsync();
        listener.Stop();
        await client.CloseAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await client.SendBinaryAsync(new byte[] { 1 }));
        await client.DisposeAsync();
        await server.DisposeAsync();
    }

    [Fact]
    public async Task ConnectAsync_LoopbackHostname_ResolvesAndConnects()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var connectTask = TcpTransport.ConnectAsync("localhost", port);
            var accepted = await listener.AcceptTcpClientAsync();
            await using var server = TcpTransport.FromConnectedClient(accepted);
            await using var client = await connectTask.WaitAsync(TimeSpan.FromSeconds(10));
            await client.SendTextAsync("hello");
            var frame = Assert.IsType<TransportFrame.Text>(await server.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal("hello", frame.Value);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task ConnectAddressesAsync_FallsBackToSecondAddressWhenFirstIsUnreachable()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            // 203.0.113.1 (TEST-NET-3) and the loopback listener: the unreachable address must not
            // prevent the second attempt from winning quickly.
            var addresses = new IPAddress[] { IPAddress.Parse("203.0.113.1"), IPAddress.Loopback };
            var connectTask = TcpTransport.ConnectAddressesAsync(addresses, port, TimeSpan.FromMilliseconds(100), CancellationToken.None);
            var accepted = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
            using var socket = await connectTask.WaitAsync(TimeSpan.FromSeconds(10));
            using var acceptedClient = accepted;
            Assert.Equal(AddressFamily.InterNetwork, socket.AddressFamily);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task ConnectAddressesAsync_CancellationStopsPendingAttempts()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            TcpTransport.ConnectAddressesAsync([IPAddress.Parse("203.0.113.1")], 47821, TimeSpan.FromMilliseconds(100), cts.Token));
    }
}
