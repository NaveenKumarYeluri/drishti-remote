using System.Net;
using System.Net.Sockets;
using DrishtiRemote.Core.Protocol;

namespace DrishtiRemote.Server;

/// <summary>
/// Minimal UDP endpoint reflector for NAT discovery. Replies to fixed-size nonce requests with
/// the public IP address and port the server observed (IPv4 or IPv6). It is intentionally stateless
/// and unauthenticated: it reveals only what any UDP peer already sees and stores nothing.
/// </summary>
public sealed class RelayUdpReflector : IDisposable
{
    public const int MaxRequestsPerIpPerSecond = 60;
    private const int MaxTrackedIps = 4096;
    private const long RateWindowMs = 1000;
    private const long SweepIntervalMs = 10_000;

    private readonly Socket _socket;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private int _disposed;

    public RelayUdpReflector(IPAddress bindAddress, int port)
    {
        ArgumentNullException.ThrowIfNull(bindAddress);
        _socket = CreateSocket(bindAddress, port);
        Port = ((IPEndPoint)_socket.LocalEndPoint!).Port;
        SupportsIPv4 = _socket.AddressFamily == AddressFamily.InterNetwork || _socket.DualMode;
        SupportsIPv6 = _socket.AddressFamily == AddressFamily.InterNetworkV6;
        _loop = Task.Run(LoopAsync);
    }

    public int Port { get; }

    public bool SupportsIPv4 { get; }

    public bool SupportsIPv6 { get; }

    private static Socket CreateSocket(IPAddress bindAddress, int port)
    {
        if (bindAddress.IsIPv4MappedToIPv6)
        {
            bindAddress = bindAddress.MapToIPv4();
        }

        if (bindAddress.Equals(IPAddress.Any))
        {
            // Prefer one dual-stack socket so IPv4 and IPv6 clients can use the same advertised port.
            try
            {
                return Bind(AddressFamily.InterNetworkV6, IPAddress.IPv6Any, port, dualMode: true);
            }
            catch (SocketException)
            {
                return Bind(AddressFamily.InterNetwork, IPAddress.Any, port, dualMode: false);
            }
            catch (NotSupportedException)
            {
                return Bind(AddressFamily.InterNetwork, IPAddress.Any, port, dualMode: false);
            }
        }

        if (bindAddress.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return Bind(AddressFamily.InterNetworkV6, bindAddress, port, dualMode: bindAddress.Equals(IPAddress.IPv6Any));
        }

        if (bindAddress.AddressFamily != AddressFamily.InterNetwork)
        {
            throw new ArgumentException("UDP reflection supports IPv4 and IPv6 bind addresses only.", nameof(bindAddress));
        }

        return Bind(AddressFamily.InterNetwork, bindAddress, port, dualMode: false);
    }

    private static Socket Bind(AddressFamily family, IPAddress address, int port, bool dualMode)
    {
        var socket = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    socket.IOControl(unchecked((int)0x9800000C), new byte[4], null);
                }
                catch
                {
                    // Best effort; receive loop also ignores transient reset errors.
                }
            }

            if (family == AddressFamily.InterNetworkV6)
            {
                socket.DualMode = dualMode;
            }

            socket.Bind(new IPEndPoint(address, port));
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private async Task LoopAsync()
    {
        var receiveBuffer = new byte[512];
        var rateLimits = new Dictionary<IPAddress, RateEntry>();
        var lastSweepMs = Environment.TickCount64;
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                SocketReceiveFromResult result;
                try
                {
                    EndPoint remote = _socket.AddressFamily == AddressFamily.InterNetworkV6
                        ? new IPEndPoint(IPAddress.IPv6Any, 0)
                        : new IPEndPoint(IPAddress.Any, 0);
                    result = await _socket.ReceiveFromAsync(
                        receiveBuffer.AsMemory(),
                        SocketFlags.None,
                        remote,
                        _cts.Token).ConfigureAwait(false);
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

                    // On Windows a previous reply to a closed port can surface as a transient
                    // connection-reset error on the next receive; keep serving other peers.
                    continue;
                }

                if (result.ReceivedBytes <= 0 ||
                    result.RemoteEndPoint is not IPEndPoint remoteEndPoint ||
                    !UdpReflection.TryParseRequest(receiveBuffer.AsSpan(0, result.ReceivedBytes), out var nonce))
                {
                    continue;
                }

                var address = remoteEndPoint.Address;
                if (address.IsIPv4MappedToIPv6)
                {
                    address = address.MapToIPv4();
                }

                if (!AllowRequest(rateLimits, address, ref lastSweepMs))
                {
                    continue;
                }

                try
                {
                    var response = UdpReflection.BuildResponse(nonce, address, remoteEndPoint.Port);
                    var target = address.AddressFamily == AddressFamily.InterNetwork && _socket.AddressFamily == AddressFamily.InterNetworkV6
                        ? new IPEndPoint(remoteEndPoint.Address, remoteEndPoint.Port)
                        : new IPEndPoint(address, remoteEndPoint.Port);
                    await _socket.SendToAsync(response, SocketFlags.None, target, _cts.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or ArgumentException)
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

    private static bool AllowRequest(Dictionary<IPAddress, RateEntry> limits, IPAddress address, ref long lastSweepMs)
    {
        var now = Environment.TickCount64;
        if (now - lastSweepMs >= SweepIntervalMs)
        {
            lastSweepMs = now;
            List<IPAddress>? expired = null;
            foreach (var (ip, entry) in limits)
            {
                if (now - entry.WindowStartMs >= RateWindowMs * 2)
                {
                    (expired ??= []).Add(ip);
                }
            }

            if (expired is not null)
            {
                foreach (var ip in expired)
                {
                    limits.Remove(ip);
                }
            }
        }

        if (limits.TryGetValue(address, out var current))
        {
            if (now - current.WindowStartMs < RateWindowMs)
            {
                if (current.Count >= MaxRequestsPerIpPerSecond)
                {
                    return false;
                }

                limits[address] = current with { Count = current.Count + 1 };
                return true;
            }
        }
        else if (limits.Count >= MaxTrackedIps)
        {
            return false;
        }

        limits[address] = new RateEntry(now, 1);
        return true;
    }

    private readonly record struct RateEntry(long WindowStartMs, int Count);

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
            _socket.Dispose();
        }
        catch
        {
            // ignored
        }
    }
}
