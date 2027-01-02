using System.Text;

namespace DrishtiRemote.Core.Net;

/// <summary>
/// Parsed or outgoing <c>drishti-pair://v1?...</c> pairing link used for QR-code pairing and
/// copy-paste sharing. Never carries unattended passwords; the rotating one-time code is opt-in.
/// </summary>
public sealed record PairingInfo
{
    public string? DeviceId { get; init; }
    public string? Name { get; init; }
    public string? RelayUrl { get; init; }
    public string? DirectAddress { get; init; }
    public string? Code { get; init; }
}

/// <summary>Builds and validates <c>drishti-pair://v1</c> URIs shared across Windows, Linux, and Android.</summary>
public static class PairingLink
{
    public const string Scheme = "drishti-pair";
    public const string VersionHost = "v1";
    public const int MaxUriLength = 512;

    public static string Build(PairingInfo info, bool includeCode = false)
    {
        ArgumentNullException.ThrowIfNull(info);

        var id = info.DeviceId?.Trim();
        var hasId = !string.IsNullOrEmpty(id) && IsValidDeviceId(id);

        string? direct = null;
        if (!string.IsNullOrWhiteSpace(info.DirectAddress) &&
            EndpointParser.TryParseDirectAddress(info.DirectAddress, Transport.TcpTransport.DefaultPort, out var host, out var port))
        {
            direct = host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";
        }

        if (!hasId && direct is null)
        {
            throw new ArgumentException("Pairing link requires a valid 9-digit device ID or direct address.", nameof(info));
        }

        var parts = new List<string>(5);
        if (hasId)
        {
            parts.Add("id=" + Uri.EscapeDataString(id!));
        }

        var name = SanitizeName(info.Name);
        if (name.Length > 0)
        {
            parts.Add("name=" + Uri.EscapeDataString(name));
        }

        if (!string.IsNullOrWhiteSpace(info.RelayUrl) &&
            EndpointParser.TryNormalizeRelayUrl(info.RelayUrl, out var relayUri) &&
            relayUri is not null)
        {
            parts.Add("relay=" + Uri.EscapeDataString(relayUri.ToString().TrimEnd('/')));
        }

        if (direct is not null)
        {
            parts.Add("direct=" + Uri.EscapeDataString(direct));
        }

        if (includeCode)
        {
            var code = Security.OneTimeCode.Normalize(info.Code);
            if (code.Length == Security.OneTimeCode.Length)
            {
                parts.Add("code=" + Uri.EscapeDataString(code));
            }
        }

        return $"{Scheme}://{VersionHost}?{string.Join('&', parts)}";
    }

    public static bool TryParse(string? raw, out PairingInfo? info)
    {
        info = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length > MaxUriLength)
        {
            return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Host, VersionHost, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string? deviceId = null;
        string? name = null;
        string? relayUrl = null;
        string? directAddress = null;
        string? code = null;

        var query = uri.Query;
        if (query.StartsWith('?'))
        {
            query = query[1..];
        }

        if (query.Length > 0)
        {
            foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }

                var key = pair[..eq].ToLowerInvariant();
                string value;
                try
                {
                    value = Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
                }
                catch (UriFormatException)
                {
                    return false;
                }

                switch (key)
                {
                    case "id":
                        var candidateId = value.Trim();
                        if (!IsValidDeviceId(candidateId))
                        {
                            return false;
                        }

                        deviceId = candidateId;
                        break;

                    case "name":
                        var sanitized = SanitizeName(value);
                        if (sanitized.Length > 0)
                        {
                            name = sanitized;
                        }

                        break;

                    case "relay":
                        if (!EndpointParser.TryNormalizeRelayUrl(value, out var parsedRelay) || parsedRelay is null)
                        {
                            return false;
                        }

                        relayUrl = parsedRelay.ToString().TrimEnd('/');
                        break;

                    case "direct":
                        if (!EndpointParser.TryParseDirectAddress(value, Transport.TcpTransport.DefaultPort, out var directHost, out var directPort))
                        {
                            return false;
                        }

                        directAddress = directHost.Contains(':') ? $"[{directHost}]:{directPort}" : $"{directHost}:{directPort}";
                        break;

                    case "code":
                        var normalizedCode = Security.OneTimeCode.Normalize(value);
                        if (normalizedCode.Length != Security.OneTimeCode.Length)
                        {
                            return false;
                        }

                        foreach (var ch in normalizedCode)
                        {
                            if (!char.IsAsciiLetterOrDigit(ch))
                            {
                                return false;
                            }
                        }

                        code = normalizedCode;
                        break;

                    case "password":
                    case "pass":
                    case "secret":
                        // Never accept plaintext unattended passwords in pairing URIs.
                        return false;
                }
            }
        }

        if (deviceId is null && directAddress is null)
        {
            return false;
        }

        info = new PairingInfo
        {
            DeviceId = deviceId,
            Name = name,
            RelayUrl = relayUrl,
            DirectAddress = directAddress,
            Code = code,
        };
        return true;
    }

    private static bool IsValidDeviceId(string value)
    {
        if (value.Length != 9)
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (ch is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }

    private static string SanitizeName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(Math.Min(value.Length, 64));
        foreach (var ch in value)
        {
            if (char.IsControl(ch) || ch is '\u061C' or '\u200E' or '\u200F' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069'))
            {
                continue;
            }

            builder.Append(ch);
            if (builder.Length >= 64)
            {
                break;
            }
        }

        return builder.ToString().Trim();
    }
}
