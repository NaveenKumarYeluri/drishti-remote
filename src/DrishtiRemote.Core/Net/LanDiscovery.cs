using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DrishtiRemote.Core.Net;

public sealed record DiscoveredDevice
{
    public string DeviceId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Platform { get; init; } = "windows";
    public string Version { get; init; } = "0.1.0";
    public int DirectPort { get; init; }
    public IPAddress Address { get; init; } = IPAddress.Loopback;
    public DateTime LastSeenUtc { get; init; }

    public string EndPointText => $"{Address}:{DirectPort}";
}

/// <summary>
/// Zero-configuration LAN discovery over UDP. Devices announce themselves periodically to a
/// link-local multicast group and the IPv4 broadcast address; an announcer and listener can
/// coexist on the same machine (SO_REUSEADDR) which keeps local testing simple.
/// </summary>
public static class LanDiscoveryProtocol
{
    public const int DefaultUdpPort = 47825;
    public const string Magic = "DRISHTI_DISCOVERY_V1";
    public static readonly IPAddress MulticastGroup = IPAddress.Parse("239.255.47.82");
    public static readonly TimeSpan AnnounceInterval = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan DefaultMaxAge = TimeSpan.FromSeconds(12);
}

internal sealed class DiscoveryPacket
{
    public string Magic { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Platform { get; set; } = "windows";
    public int DirectPort { get; set; }
    public string Version { get; set; } = "0.1.0";
}

public sealed class LanDiscoveryAnnouncer : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly DiscoveryPacket _packet;
    private readonly int _udpPort;
    private UdpClient? _socket;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public LanDiscoveryAnnouncer(string deviceId, string name, int directPort, string version = "0.1.0", string platform = "windows", int udpPort = LanDiscoveryProtocol.DefaultUdpPort)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        _udpPort = udpPort;
        _packet = new DiscoveryPacket
        {
            Magic = LanDiscoveryProtocol.Magic,
            DeviceId = deviceId,
            Name = string.IsNullOrWhiteSpace(name) ? "Windows PC" : name.Trim(),
            Platform = platform,
            DirectPort = directPort,
            Version = version,
        };
    }

    public bool IsRunning => _loop is not null && !_loop.IsCompleted;

    public void Start()
    {
        if (_loop is not null)
        {
            return;
        }

        var socket = new UdpClient(AddressFamily.InterNetwork);
        socket.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        socket.Client.Bind(new IPEndPoint(IPAddress.Any, _udpPort));
        socket.EnableBroadcast = true;
        socket.MulticastLoopback = true;
        try
        {
            socket.JoinMulticastGroup(LanDiscoveryProtocol.MulticastGroup);
        }
        catch (SocketException)
        {
            // Multicast may be unavailable on some virtual adapters; broadcast still works.
        }

        _socket = socket;
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => AnnounceLoopAsync(socket, _cts.Token));
    }

    private async Task AnnounceLoopAsync(UdpClient socket, CancellationToken ct)
    {
        var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(_packet, JsonOptions));
        var targets = BuildTargets(_udpPort);
        while (!ct.IsCancellationRequested)
        {
            foreach (var target in targets)
            {
                try
                {
                    await socket.SendAsync(payload, payload.Length, target).ConfigureAwait(false);
                }
                catch (SocketException)
                {
                    // A network change can invalidate a broadcast target; ignore and retry next round.
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
            }

            try
            {
                await Task.Delay(LanDiscoveryProtocol.AnnounceInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private static List<IPEndPoint> BuildTargets(int port)
    {
        var targets = new List<IPEndPoint>
        {
            new(LanDiscoveryProtocol.MulticastGroup, port),
            new(IPAddress.Broadcast, port),
            new(IPAddress.Loopback, port),
        };

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || unicast.IPv4Mask is null)
                    {
                        continue;
                    }

                    var addressBytes = unicast.Address.GetAddressBytes();
                    var maskBytes = unicast.IPv4Mask.GetAddressBytes();
                    var broadcast = new byte[4];
                    for (var i = 0; i < 4; i++)
                    {
                        broadcast[i] = (byte)(addressBytes[i] | (maskBytes[i] ^ 0xFF));
                    }

                    var endpoint = new IPEndPoint(new IPAddress(broadcast), port);
                    if (!targets.Contains(endpoint))
                    {
                        targets.Add(endpoint);
                    }
                }
            }
        }
        catch (NetworkInformationException)
        {
            // Keep the basic targets if adapter enumeration fails.
        }

        return targets;
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is null)
        {
            return;
        }

        _cts.Cancel();
        try
        {
            _socket?.Dispose();
        }
        catch
        {
            // ignored
        }

        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch
            {
                // ignored
            }
        }

        _cts.Dispose();
        _socket = null;
        _loop = null;
        _cts = null;
    }
}

public sealed class LanDiscoveryListener : IAsyncDisposable
{
    private const int MaxDiscoveredDevices = 256;
    private static readonly JsonSerializerOptions ReceiveJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly int _udpPort;
    private readonly string? _excludeDeviceId;
    private readonly ConcurrentDictionary<string, DiscoveredDevice> _devices = new(StringComparer.Ordinal);
    private UdpClient? _socket;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public LanDiscoveryListener(string? excludeDeviceId = null, int udpPort = LanDiscoveryProtocol.DefaultUdpPort)
    {
        _excludeDeviceId = excludeDeviceId;
        _udpPort = udpPort;
    }

    public bool IsRunning => _loop is not null && !_loop.IsCompleted;

    public void Start()
    {
        if (_loop is not null)
        {
            return;
        }

        var socket = new UdpClient(AddressFamily.InterNetwork);
        socket.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        socket.Client.Bind(new IPEndPoint(IPAddress.Any, _udpPort));
        socket.EnableBroadcast = true;
        socket.MulticastLoopback = true;
        try
        {
            socket.JoinMulticastGroup(LanDiscoveryProtocol.MulticastGroup);
        }
        catch (SocketException)
        {
            // Fall back to broadcast-only reception.
        }

        _socket = socket;
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => ReceiveLoopAsync(socket, _cts.Token));
    }

    public IReadOnlyList<DiscoveredDevice> GetDevices(TimeSpan? maxAge = null)
    {
        var cutoff = DateTime.UtcNow - (maxAge ?? LanDiscoveryProtocol.DefaultMaxAge);

        foreach (var kvp in _devices)
        {
            if (kvp.Value.LastSeenUtc < cutoff)
            {
                _devices.TryRemove(kvp.Key, out _);
            }
        }

        return _devices.Values
            .Where(d => d.LastSeenUtc >= cutoff)
            .OrderByDescending(d => d.LastSeenUtc)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private async Task ReceiveLoopAsync(UdpClient socket, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await socket.ReceiveAsync(ct).ConfigureAwait(false);
                HandleDatagram(result.Buffer, result.RemoteEndPoint.Address);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                // A single malformed datagram (e.g. ICMP port unreachable on Windows) must not stop discovery.
                if (ct.IsCancellationRequested)
                {
                    return;
                }
            }
        }
    }

    private void HandleDatagram(byte[] buffer, IPAddress address)
    {
        if (buffer.Length is 0 or > 4096)
        {
            return;
        }

        DiscoveryPacket? packet;
        try
        {
            packet = JsonSerializer.Deserialize<DiscoveryPacket>(buffer, ReceiveJsonOptions);
        }
        catch (JsonException)
        {
            return;
        }

        if (packet is null || packet.Magic != LanDiscoveryProtocol.Magic)
        {
            return;
        }

        var deviceId = SanitizeField(packet.DeviceId, string.Empty, 32);
        if (deviceId.Length is < 3 or > 32 || packet.DirectPort is < 1 or > 65535)
        {
            return;
        }

        if (_excludeDeviceId is not null && string.Equals(deviceId, _excludeDeviceId, StringComparison.Ordinal))
        {
            return;
        }

        if (!_devices.ContainsKey(deviceId) && _devices.Count >= MaxDiscoveredDevices)
        {
            var cutoff = DateTime.UtcNow - LanDiscoveryProtocol.DefaultMaxAge;
            foreach (var kvp in _devices)
            {
                if (kvp.Value.LastSeenUtc < cutoff)
                {
                    _devices.TryRemove(kvp.Key, out _);
                }
            }

            if (_devices.Count >= MaxDiscoveredDevices)
            {
                return;
            }
        }

        var name = SanitizeField(packet.Name, "Windows PC", 64);

        // If an announcement arrives via loopback while the device also announced a LAN address,
        // keep the more useful non-loopback address until it expires.
        var device = new DiscoveredDevice
        {
            DeviceId = deviceId,
            Name = name,
            Platform = SanitizeField(packet.Platform, "windows", 32),
            Version = SanitizeField(packet.Version, "0.1.0", 32),
            DirectPort = packet.DirectPort,
            Address = address,
            LastSeenUtc = DateTime.UtcNow,
        };

        _devices.AddOrUpdate(deviceId, device, (_, existing) =>
        {
            if (address.Equals(IPAddress.Loopback) && !existing.Address.Equals(IPAddress.Loopback) && existing.LastSeenUtc > DateTime.UtcNow.AddSeconds(-4))
            {
                return existing with { LastSeenUtc = DateTime.UtcNow };
            }

            return device;
        });
    }

    private static string SanitizeField(string? value, string fallback, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var builder = new StringBuilder(Math.Min(value.Length, maxLength));
        foreach (var ch in value)
        {
            if (char.IsControl(ch) || ch is '\u061C' or '\u200E' or '\u200F' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069'))
            {
                continue;
            }

            builder.Append(ch);
            if (builder.Length >= maxLength)
            {
                break;
            }
        }

        var trimmed = builder.ToString().Trim();
        return trimmed.Length == 0 ? fallback : trimmed;
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is null)
        {
            return;
        }

        _cts.Cancel();
        try
        {
            _socket?.Dispose();
        }
        catch
        {
            // ignored
        }

        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch
            {
                // ignored
            }
        }

        _cts.Dispose();
        _socket = null;
        _loop = null;
        _cts = null;
    }
}
