using System.Net;

namespace DrishtiRemote.Core.Transport;

/// <summary>
/// Validation and normalization for the optional HTTP proxy used by relay WebSocket connections.
/// Only unauthenticated HTTP/HTTPS proxies are supported; an empty value means a direct connection.
/// </summary>
public static class ProxyRules
{
    public const int MaxProxyUrlLength = 512;

    /// <summary>
    /// Accepts an empty value (direct connection) or an http:// / https:// proxy URL with an optional
    /// port. A bare host[:port] defaults to http://. Credentials, paths, queries and fragments are rejected.
    /// </summary>
    public static bool TryNormalizeProxyUrl(string? input, out string? normalized)
    {
        normalized = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            return true;
        }

        var value = input.Trim();
        if (value.Length > MaxProxyUrlLength)
        {
            return false;
        }

        if (!value.Contains("://", StringComparison.Ordinal))
        {
            value = "http://" + value;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var parsed))
        {
            return false;
        }

        var scheme = parsed.Scheme.ToLowerInvariant();
        if (scheme is not ("http" or "https"))
        {
            return false;
        }

        if (parsed.UserInfo.Length > 0)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(parsed.Host))
        {
            return false;
        }

        if (parsed.AbsolutePath is not ("/" or "") ||
            parsed.Query.Length > 0 ||
            parsed.Fragment.Length > 0)
        {
            return false;
        }

        if (parsed.Port is < 1 or > 65535)
        {
            return false;
        }

        var builder = new UriBuilder(parsed)
        {
            Path = string.Empty,
            Query = string.Empty,
            Fragment = string.Empty,
        };
        normalized = builder.Uri.GetLeftPart(UriPartial.Authority);
        return true;
    }

    /// <summary>
    /// Builds an <see cref="IWebProxy"/> for the configured proxy URL. Returns null for an empty or
    /// invalid value so callers keep their direct/default connection behavior.
    /// </summary>
    public static IWebProxy? CreateWebProxy(string? proxyUrl)
    {
        if (!TryNormalizeProxyUrl(proxyUrl, out var normalized) || string.IsNullOrWhiteSpace(normalized))
        {
            return null;
        }

        return new WebProxy(new Uri(normalized, UriKind.Absolute))
        {
            BypassProxyOnLocal = false,
        };
    }
}
