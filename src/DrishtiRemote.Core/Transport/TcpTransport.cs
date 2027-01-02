using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace DrishtiRemote.Core.Transport;

/// <summary>
/// Length-prefixed TCP transport used for direct / LAN sessions. Frame layout:
/// [kind:1][length:int32 big-endian][payload]. Text frames are UTF-8, binary frames carry
/// AES-GCM sealed session packets. The bytes before the handshake completes are plaintext
/// SRP messages, which are designed to be safe to send over an untrusted channel.
/// </summary>
public sealed class TcpTransport : ITransport
{
    public const int DefaultPort = 47821;
    public const int MaxFrameBytes = 16 * 1024 * 1024;
    internal static readonly TimeSpan HappyEyeballsDelay = TimeSpan.FromMilliseconds(250);
    private const byte FrameKindText = 1;
    private const byte FrameKindBinary = 2;
    private const int HeaderSize = 5;

    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly byte[] _sendHeader = new byte[HeaderSize];
    private readonly byte[] _receiveHeader = new byte[HeaderSize];
    private int _closed;

    private TcpTransport(TcpClient client)
    {
        _client = client;
        _stream = client.GetStream();
    }

    public TransportKind Kind => TransportKind.DirectTcp;

    public string? RemoteEndPoint => _client.Client.RemoteEndPoint?.ToString();

    /// <summary>Wraps an already-connected socket, e.g. one returned by <see cref="TcpListener.AcceptTcpClientAsync(CancellationToken)"/>.</summary>
    public static TcpTransport FromConnectedClient(TcpClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (!client.Connected)
        {
            client.Dispose();
            throw new ArgumentException("The TCP client is not connected.", nameof(client));
        }

        client.NoDelay = true;
        return new TcpTransport(client);
    }

    public static async Task<TcpTransport> ConnectAsync(string host, int port, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port));
        }

        var trimmedHost = host.Trim();
        IReadOnlyList<IPAddress> addresses;
        if (IPAddress.TryParse(trimmedHost, out var literal))
        {
            addresses = [literal];
        }
        else
        {
            addresses = await Dns.GetHostAddressesAsync(trimmedHost, cancellationToken).ConfigureAwait(false);
        }

        if (addresses.Count == 0)
        {
            throw new SocketException((int)SocketError.HostNotFound);
        }

        var socket = await ConnectAddressesAsync(addresses, port, HappyEyeballsDelay, cancellationToken).ConfigureAwait(false);
        try
        {
            socket.NoDelay = true;
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            return new TcpTransport(new TcpClient { Client = socket, NoDelay = true });
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Happy-eyeballs style TCP connect: tries IPv6/IPv4 addresses in parallel with a 250 ms stagger so
    /// a broken or filtered address family does not stall the session until the overall timeout.
    /// </summary>
    internal static async Task<Socket> ConnectAddressesAsync(
        IReadOnlyList<IPAddress> addresses,
        int port,
        TimeSpan staggerDelay,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        if (addresses.Count == 0)
        {
            throw new SocketException((int)SocketError.HostNotFound);
        }

        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pending = new List<Task<Socket>>(addresses.Count);
        Exception? lastError = null;
        Socket? winner = null;
        try
        {
            for (var i = 0; i < addresses.Count && winner is null; i++)
            {
                pending.Add(ConnectOneAsync(addresses[i], port, attemptCts.Token));
                var waitForNext = i + 1 < addresses.Count;
                while (true)
                {
                    Task completed;
                    if (waitForNext)
                    {
                        var delay = Task.Delay(staggerDelay, cancellationToken);
                        completed = await Task.WhenAny(pending.Cast<Task>().Append(delay)).ConfigureAwait(false);
                        if (completed == delay)
                        {
                            break;
                        }
                    }
                    else
                    {
                        completed = await Task.WhenAny(pending.Cast<Task>()).ConfigureAwait(false);
                    }

                    var socketTask = (Task<Socket>)completed;
                    pending.Remove(socketTask);
                    try
                    {
                        winner = await socketTask.ConfigureAwait(false);
                        break;
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        lastError = ex;
                        if (pending.Count == 0 && !waitForNext)
                        {
                            break;
                        }
                    }
                }
            }

            while (winner is null && pending.Count > 0)
            {
                var socketTask = await Task.WhenAny(pending).WaitAsync(cancellationToken).ConfigureAwait(false);
                pending.Remove(socketTask);
                try
                {
                    winner = await socketTask.ConfigureAwait(false);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    lastError = ex;
                }
            }

            if (winner is not null)
            {
                return winner;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (lastError is not null)
            {
                throw lastError;
            }

            throw new SocketException((int)SocketError.HostUnreachable);
        }
        finally
        {
            attemptCts.Cancel();
            // Close any losing attempts that completed around the winning connect.
            _ = Task.WhenAll(pending.Select(async task =>
            {
                try
                {
                    var socket = await task.ConfigureAwait(false);
                    socket.Dispose();
                }
                catch
                {
                    // Expected for canceled/failed attempts.
                }
            }));
        }
    }

    private static async Task<Socket> ConnectOneAsync(IPAddress address, int port, CancellationToken cancellationToken)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), cancellationToken).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public Task SendTextAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        return SendFrameAsync(FrameKindText, Encoding.UTF8.GetBytes(text), cancellationToken);
    }

    public Task SendBinaryAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        return SendFrameAsync(FrameKindBinary, data, cancellationToken);
    }

    private async Task SendFrameAsync(byte kind, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        if (payload.Length > MaxFrameBytes)
        {
            throw new InvalidOperationException($"Frame of {payload.Length} bytes exceeds the {MaxFrameBytes} byte limit.");
        }

        if (Volatile.Read(ref _closed) != 0)
        {
            throw new ObjectDisposedException(nameof(TcpTransport));
        }

        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _closed) != 0)
            {
                throw new ObjectDisposedException(nameof(TcpTransport));
            }

            _sendHeader[0] = kind;
            BinaryPrimitives.WriteInt32BigEndian(_sendHeader.AsSpan(1), payload.Length);
            await _stream.WriteAsync(_sendHeader, cancellationToken).ConfigureAwait(false);
            if (!payload.IsEmpty)
            {
                await _stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            }

            await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task<TransportFrame?> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _closed) != 0)
        {
            return null;
        }

        var header = _receiveHeader;
        try
        {
            var first = await _stream.ReadAsync(header.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
            if (first == 0)
            {
                return null;
            }

            await _stream.ReadExactlyAsync(header.AsMemory(1, HeaderSize - 1), cancellationToken).ConfigureAwait(false);
            var kind = header[0];
            var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1));
            if (length < 0 || length > MaxFrameBytes)
            {
                return null;
            }

            var payload = new byte[length];
            if (length > 0)
            {
                await _stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
            }

            return kind switch
            {
                FrameKindText => new TransportFrame.Text(Encoding.UTF8.GetString(payload)),
                FrameKindBinary => new TransportFrame.Binary(payload),
                _ => null,
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or ObjectDisposedException or SocketException)
        {
            return null;
        }
    }

    public Task CloseAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return Task.CompletedTask;
        }

        try
        {
            _stream.Dispose();
        }
        catch
        {
            // ignored
        }

        try
        {
            _client.Dispose();
        }
        catch
        {
            // ignored
        }

        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync().ConfigureAwait(false);
        _sendLock.Dispose();
    }
}
