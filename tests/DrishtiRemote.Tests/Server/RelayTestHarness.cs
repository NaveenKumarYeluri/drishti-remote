using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DrishtiRemote.Tests.Server;

public sealed class RelayServerFixture : IAsyncLifetime
{
    public const string ControlToken = "test-control-token";
    private readonly bool _enableUdp;
    private readonly int _port;
    private WebApplication? _app;
    private RelayUdpReflector? _reflector;

    public RelayServerFixture()
        : this(enableUdp: false)
    {
    }

    internal RelayServerFixture(bool enableUdp)
        : this(enableUdp, port: 0)
    {
    }

    internal RelayServerFixture(bool enableUdp, int port)
    {
        _enableUdp = enableUdp;
        _port = port;
    }

    public string HttpUrl { get; private set; } = string.Empty;

    public int UdpPort => _reflector?.Port ?? 0;

    public RelayHub Hub => _app?.Services.GetRequiredService<RelayHub>() ?? throw new InvalidOperationException("Server fixture is not running.");

    public string WsUrl(string path) => HttpUrl.Replace("http://", "ws://", StringComparison.Ordinal).TrimEnd('/') + path;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://127.0.0.1:{_port}");
        builder.Services.AddSingleton<RelayHub>();

        if (_enableUdp)
        {
            _reflector = new RelayUdpReflector(System.Net.IPAddress.Loopback, 0);
        }

        _app = builder.Build();
        _app.MapRelayEndpoints(ControlToken);
        await _app.StartAsync();

        if (_reflector is not null)
        {
            _app.Services.GetRequiredService<RelayHub>().UdpReflectorPort = _reflector.Port;
        }

        var addresses = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
        HttpUrl = addresses.First();
    }

    public async ValueTask DisposeAsync()
    {
        var app = _app;
        _app = null;
        if (app is not null)
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }

        var reflector = _reflector;
        _reflector = null;
        reflector?.Dispose();
    }
}

public sealed record WsInbound(SignalMessage? Signal, byte[]? Binary);

public sealed class TestWsClient : IAsyncDisposable
{
    private readonly ClientWebSocket _socket = new();
    private readonly Channel<WsInbound> _inbound = Channel.CreateUnbounded<WsInbound>();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private Task? _receiveLoop;

    public async Task ConnectAsync(string url)
    {
        await _socket.ConnectAsync(new Uri(url), CancellationToken.None);
        _receiveLoop = Task.Run(ReceiveLoopAsync);
    }

    public async Task SendJsonAsync(SignalMessage message)
    {
        var json = SignalMessageSerializer.Serialize(message);
        await SendRawAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text);
    }

    public Task SendBinaryAsync(byte[] data) => SendRawAsync(data, WebSocketMessageType.Binary);

    private async Task SendRawAsync(byte[] data, WebSocketMessageType type)
    {
        await _sendLock.WaitAsync();
        try
        {
            await _socket.SendAsync(data.AsMemory(), type, endOfMessage: true, CancellationToken.None);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task<WsInbound> ReceiveAsync(int timeoutMs = 4000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            return await _inbound.Reader.ReadAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException($"No WebSocket message received within {timeoutMs} ms.");
        }
        catch (ChannelClosedException)
        {
            throw new InvalidOperationException("WebSocket was closed before a message arrived.");
        }
    }

    public async Task<SignalMessage> ReceiveSignalAsync(string expectedType, int timeoutMs = 4000)
    {
        while (true)
        {
            var inbound = await ReceiveAsync(timeoutMs);
            if (inbound.Signal is not null)
            {
                if (inbound.Signal.Type != expectedType)
                {
                    throw new Xunit.Sdk.XunitException($"Expected signal '{expectedType}' but received '{inbound.Signal.Type}' ({inbound.Signal.Code}: {inbound.Signal.Message}).");
                }

                return inbound.Signal;
            }
        }
    }

    public async Task<byte[]> ReceiveBinaryAsync(int timeoutMs = 4000)
    {
        while (true)
        {
            var inbound = await ReceiveAsync(timeoutMs);
            if (inbound.Binary is not null)
            {
                return inbound.Binary;
            }
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (_socket.State == WebSocketState.Open)
            {
                using var stream = new MemoryStream();
                WebSocketMessageType? type = null;
                while (true)
                {
                    var result = await _socket.ReceiveAsync(buffer.AsMemory(), CancellationToken.None);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        _inbound.Writer.TryComplete();
                        return;
                    }

                    type ??= result.MessageType;
                    stream.Write(buffer, 0, result.Count);
                    if (result.EndOfMessage)
                    {
                        break;
                    }
                }

                if (type == WebSocketMessageType.Text)
                {
                    var text = Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
                    var message = SignalMessageSerializer.TryDeserialize(text);
                    await _inbound.Writer.WriteAsync(new WsInbound(message, null));
                }
                else
                {
                    await _inbound.Writer.WriteAsync(new WsInbound(null, stream.ToArray()));
                }
            }
        }
        catch
        {
            // Connection closed.
        }
        finally
        {
            _inbound.Writer.TryComplete();
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_socket.State == WebSocketState.Open)
            {
                using var cts = new CancellationTokenSource(1000);
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", cts.Token);
            }
        }
        catch
        {
            // ignored
        }

        _socket.Dispose();
        if (_receiveLoop is not null)
        {
            try { await _receiveLoop.WaitAsync(TimeSpan.FromSeconds(2)); } catch { /* ignore */ }
        }
    }
}
