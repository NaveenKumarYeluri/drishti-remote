using System.Net;
using System.Net.Sockets;
using DrishtiRemote.Core.Protocol;

namespace DrishtiRemote.Server;

/// <summary>
/// Minimal UDP endpoint reflector for NAT discovery. Replies to fixed-size nonce requests with
/// the public IPv4 address and port the server observed. It is intentionally stateless and
/// unauthenticated: it reveals only what any UDP peer already sees and stores nothing.
/// </summary>
public sealed class RelayUdpReflector : IDisposable
{
    private readonly UdpClient _udp;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private int _disposed;

    public RelayUdpReflector(IPAddress bindAddress, int port)
    {
        _udp = new UdpClient(new IPEndPoint(bindAddress, port));
        Port = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
        _loop = Task.Run(LoopAsync);
    }

    public int Port { get; }

    private async Task LoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                UdpReceiveResult result;
                try
                {
                    result = await _udp.ReceiveAsync(_cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    if (_cts.IsCancellationRequested)
                    {
                        break;
                    }

                    continue;
                }

                if (!UdpReflection.TryParseRequest(result.Buffer, out var nonce))
                {
                    continue;
                }

                var address = result.RemoteEndPoint.Address;
                if (address.IsIPv4MappedToIPv6)
                {
                    address = address.MapToIPv4();
                }

                if (address.AddressFamily != AddressFamily.InterNetwork)
                {
                    continue;
                }

                try
                {
                    var response = UdpReflection.BuildResponse(nonce, address, result.RemoteEndPoint.Port);
                    await _udp.SendAsync(response, result.RemoteEndPoint, _cts.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
                {
                    if (_cts.IsCancellationRequested)
                    {
                        break;
                    }
                }
            }
        }
        catch
        {
            // Reflection is best-effort and must never crash the server.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _cts.Cancel();
        }
        catch
        {
            // ignored
        }

        try
        {
            _udp.Dispose();
        }
        catch
        {
            // ignored
        }
    }
}
