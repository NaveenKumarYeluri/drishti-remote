using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace DrishtiRemote.Core.Net;

/// <summary>Parsing helpers for user-entered direct addresses and relay URLs.</summary>
public static class EndpointParser
{
    /// <summary>
    /// Parses "host", "host:port", "[ipv6]:port", or "tcp://host:port" (a "drishti://" prefix is also accepted).
    /// Returns false for empty input, invalid ports, or inputs containing whitespace.
    /// </summary>
    public static bool TryParseDirectAddress(string? input, int defaultPort, out string host, out int port)
    {
        host = string.Empty;
        port = defaultPort;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var value = input.Trim();
        var schemeIndex = value.IndexOf("://", StringComparison.Ordinal);
        if (schemeIndex >= 0)
        {
            var scheme = value[..schemeIndex].ToLowerInvariant();
            if (scheme is not ("tcp" or "drishti" or "drishti-direct"))
            {
                return false;
            }

            value = value[(schemeIndex + 3)..];
        }

        if (value.Length == 0 || value.Any(char.IsWhiteSpace))
        {
            return false;
        }

        string hostPart;
        string? portPart = null;

        if (value[0] == '[')
        {
            var close = value.IndexOf(']');
            if (close < 2)
            {
                return false;
            }

            hostPart = value[1..close];
            var rest = value[(close + 1)..];
            if (rest.Length > 0)
            {
                if (rest[0] != ':')
                {
                    return false;
                }

                portPart = rest[1..];
            }
        }
        else
        {
            var firstColon = value.IndexOf(':');
            var lastColon = value.LastIndexOf(':');
            if (firstColon >= 0 && firstColon == lastColon)
            {
                hostPart = value[..firstColon];
                portPart = value[(firstColon + 1)..];
            }
            else
            {
                // A bare IPv6 address (multiple colons) uses the default port.
                hostPart = value;
            }
        }

        if (hostPart.Length == 0 || hostPart.Length > 253)
        {
            return false;
        }

        if (portPart is not null)
        {
            if (!int.TryParse(portPart, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535)
            {
                return false;
            }
        }

        host = hostPart;
        return true;
    }

    /// <summary>
    /// Normalizes a relay URL: accepts ws://, wss://, http:// (mapped to ws://) and https:// (mapped to wss://).
    /// A missing scheme defaults to wss:// for public hosts and ws:// for loopback/LAN addresses.
    /// Returns false for empty or malformed URLs.
    /// </summary>
    public static bool TryNormalizeRelayUrl(string? input, out Uri? url)
    {
        url = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var value = input.Trim();
        var hasScheme = value.Contains("://", StringComparison.Ordinal);
        if (!hasScheme)
        {
            value = $"{DefaultRelayScheme(value)}://{value}";
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var parsed))
        {
            return false;
        }

        var builder = new UriBuilder(parsed);
        switch (parsed.Scheme.ToLowerInvariant())
        {
            case "ws":
            case "wss":
                break;
            case "http":
                builder.Scheme = "ws";
                break;
            case "https":
                builder.Scheme = "wss";
                break;
            default:
                return false;
        }

        if (string.IsNullOrWhiteSpace(builder.Host))
        {
            return false;
        }

        // Relay endpoints live at the root of the WebSocket host; drop trailing slashes but keep an explicit path base if provided.
        builder.Fragment = string.Empty;
        builder.Query = string.Empty;
        if (builder.Path is "/" or "")
        {
            builder.Path = string.Empty;
        }
        else
        {
            builder.Path = builder.Path.TrimEnd('/');
        }

        url = builder.Uri;
        return true;
    }

    /// <summary>Returns local IPv4 addresses that other devices on the LAN can use to reach this PC.</summary>
    public static IReadOnlyList<string> GetLocalIPv4Addresses()
    {
        var results = new List<string>();
        try
        {
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up ||
                    nic.NetworkInterfaceType is System.Net.NetworkInformation.NetworkInterfaceType.Loopback
                        or System.Net.NetworkInformation.NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    var address = unicast.Address;
                    if (address.AddressFamily == AddressFamily.InterNetwork &&
                        !IPAddress.IsLoopback(address) &&
                        !address.Equals(IPAddress.Any) &&
                        !IsIPv4LinkLocal(address))
                    {
                        var text = address.ToString();
                        if (!results.Contains(text))
                        {
                            results.Add(text);
                        }
                    }
                }
            }
        }
        catch
        {
            // ignored
        }

        return results;
    }

    /// <summary>Returns local IPv6 addresses (global unicast and unique-local) usable by LAN/direct peers.</summary>
    public static IReadOnlyList<string> GetLocalIPv6Addresses()
    {
        var results = new List<string>();
        try
        {
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up ||
                    nic.NetworkInterfaceType is System.Net.NetworkInformation.NetworkInterfaceType.Loopback
                        or System.Net.NetworkInformation.NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    var address = unicast.Address;
                    if (address.AddressFamily == AddressFamily.InterNetworkV6 &&
                        !IPAddress.IsLoopback(address) &&
                        !address.Equals(IPAddress.IPv6Any) &&
                        !address.IsIPv6Multicast &&
                        !address.IsIPv6LinkLocal &&
                        !address.IsIPv6SiteLocal)
                    {
                        var text = address.ToString();
                        if (!results.Contains(text))
                        {
                            results.Add(text);
                        }
                    }
                }
            }
        }
        catch
        {
            // ignored
        }

        return results;
    }

    /// <summary>
    /// Formats local IPv4 addresses as "ip:port" direct-connect endpoints for display.
    /// Invalid, loopback, and link-local addresses are dropped; private LAN ranges come first.
    /// </summary>
    public static IReadOnlyList<string> FormatDirectEndpoints(IEnumerable<string>? addresses, int port)
    {
        if (addresses is null || port is < 1 or > 65535)
        {
            return [];
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var results = new List<(string Endpoint, int Priority)>();
        foreach (var raw in addresses)
        {
            if (string.IsNullOrWhiteSpace(raw) || !IPAddress.TryParse(raw.Trim(), out var address))
            {
                continue;
            }

            if (address.IsIPv4MappedToIPv6)
            {
                address = address.MapToIPv4();
            }

            int endpointPriority;
            string endpoint;
            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || IsIPv4LinkLocal(address))
                {
                    continue;
                }

                endpoint = $"{address}:{port}";
                endpointPriority = IsPrivateIPv4(address) ? 0 : 1;
            }
            else if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (IPAddress.IsLoopback(address) ||
                    address.Equals(IPAddress.IPv6Any) ||
                    address.Equals(IPAddress.IPv6None) ||
                    address.IsIPv6Multicast ||
                    address.IsIPv6LinkLocal ||
                    address.IsIPv6SiteLocal)
                {
                    continue;
                }

                endpoint = $"[{address}]:{port}";
                endpointPriority = IsUniqueLocalIPv6(address) ? 2 : 3;
            }
            else
            {
                continue;
            }

            if (seen.Add(endpoint))
            {
                results.Add((endpoint, endpointPriority));
            }
        }

        return results.OrderBy(r => r.Priority).Select(r => r.Endpoint).ToList();
    }

    private static string DefaultRelayScheme(string rawWithoutScheme)
    {
        if (!Uri.TryCreate($"wss://{rawWithoutScheme}", UriKind.Absolute, out var probe) || string.IsNullOrWhiteSpace(probe.Host))
        {
            return "wss";
        }

        var host = probe.Host.Trim('[', ']').ToLowerInvariant();
        if (host == "localhost" || host.EndsWith(".local", StringComparison.Ordinal))
        {
            return "ws";
        }

        if (IPAddress.TryParse(host, out var address))
        {
            if (address.IsIPv4MappedToIPv6)
            {
                address = address.MapToIPv4();
            }

            if (IPAddress.IsLoopback(address))
            {
                return "ws";
            }

            if (address.AddressFamily == AddressFamily.InterNetwork && (IsPrivateIPv4(address) || IsIPv4LinkLocal(address)))
            {
                return "ws";
            }

            if (address.AddressFamily == AddressFamily.InterNetworkV6 && (IsUniqueLocalIPv6(address) || address.IsIPv6LinkLocal))
            {
                return "ws";
            }
        }

        return "wss";
    }

    private static bool IsUniqueLocalIPv6(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[16];
        return address.TryWriteBytes(bytes, out var written) && written == 16 && (bytes[0] & 0xFE) == 0xFC;
    }

    private static bool IsIPv4LinkLocal(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[4];
        return address.TryWriteBytes(bytes, out var written) && written == 4 && bytes[0] == 169 && bytes[1] == 254;
    }

    private static bool IsPrivateIPv4(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[4];
        if (!address.TryWriteBytes(bytes, out var written) || written != 4)
        {
            return false;
        }

        return bytes[0] == 10 ||
               (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
               (bytes[0] == 192 && bytes[1] == 168);
    }
}
