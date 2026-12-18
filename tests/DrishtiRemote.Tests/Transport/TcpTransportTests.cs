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
}
