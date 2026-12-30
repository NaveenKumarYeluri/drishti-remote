using System.Net;
using System.Net.Sockets;
using System.Text;

namespace DrishtiRemote.Tests.Server;

/// <summary>Minimal HTTP CONNECT proxy used to verify relay WebSocket proxy support in tests.</summary>
internal sealed class LocalHttpConnectProxy : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly List<Task> _tunnels = [];
    private readonly object _gate = new();
    private int _tunnelCount;

    public LocalHttpConnectProxy()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }

    public string Url => $"http://127.0.0.1:{Port}";

    public int TunnelCount => Volatile.Read(ref _tunnelCount);

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                lock (_gate)
                {
                    _tunnels.Add(Task.Run(() => HandleClientAsync(client)));
                }
            }
        }
        catch
        {
            // Listener stopped.
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var header = await ReadHeadersAsync(stream, _cts.Token).ConfigureAwait(false);
                if (header is null)
                {
                    return;
                }

                var firstLine = header.Split("\r\n", StringSplitOptions.None)[0];
                var parts = firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2 || !string.Equals(parts[0], "CONNECT", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                var target = parts[1];
                var colon = target.LastIndexOf(':');
                if (colon <= 0 || !int.TryParse(target[(colon + 1)..], out var port))
                {
                    return;
                }

                var host = target[..colon].Trim('[', ']');
                using var upstream = new TcpClient();
                await upstream.ConnectAsync(host, port, _cts.Token).ConfigureAwait(false);
                Interlocked.Increment(ref _tunnelCount);
                var upStream = upstream.GetStream();
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n"), _cts.Token).ConfigureAwait(false);

                var clientToUpstream = stream.CopyToAsync(upStream, _cts.Token);
                var upstreamToClient = upStream.CopyToAsync(stream, _cts.Token);
                await Task.WhenAny(clientToUpstream, upstreamToClient).ConfigureAwait(false);
            }
            catch
            {
                // Connection closed or proxy shutting down.
            }
        }
    }

    private static async Task<string?> ReadHeadersAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        using var collected = new MemoryStream();
        while (collected.Length < 16 * 1024)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                return null;
            }

            collected.Write(buffer, 0, read);
            var text = Encoding.ASCII.GetString(collected.GetBuffer(), 0, (int)collected.Length);
            if (text.Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                return text;
            }
        }

        return null;
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        try
        {
            await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            // ignored
        }

        List<Task> tunnels;
        lock (_gate)
        {
            tunnels = [.. _tunnels];
        }

        try
        {
            await Task.WhenAll(tunnels).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            // ignored
        }

        _cts.Dispose();
    }
}
