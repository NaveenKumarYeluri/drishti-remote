using System.Globalization;
using System.Net;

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
    /// A missing scheme defaults to ws://. Returns false for empty or malformed URLs.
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
            value = "ws://" + value;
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
                    nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                        !IPAddress.IsLoopback(unicast.Address))
                    {
                        var text = unicast.Address.ToString();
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
}
