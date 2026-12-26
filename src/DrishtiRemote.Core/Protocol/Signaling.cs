using System.Buffers.Binary;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DrishtiRemote.Core.Protocol;

/// <summary>Message type names used on the relay WebSocket control channel (JSON text frames).</summary>
public static class SignalTypes
{
    // Host <-> server
    public const string Register = "register";
    public const string Registered = "registered";
    public const string RegisterFailed = "register_failed";
    public const string Incoming = "incoming";
    public const string PeerLeft = "peer_left";

    // Controller <-> server
    public const string Connect = "connect";
    public const string SessionCreated = "session_created";
    public const string ConnectFailed = "connect_failed";

    // Session <-> server
    public const string Relay = "relay";
    public const string CloseSession = "close_session";

    // Common
    public const string Error = "error";
    public const string Info = "info";

    // Roles / failure codes
    public const string FromController = "controller";
    public const string FromHost = "host";
    public const string ErrOffline = "offline";
    public const string ErrIdTaken = "id_taken";
    public const string ErrHostBusy = "host_busy";
    public const string ErrHostUnreachable = "host_unreachable";
    public const string ErrForbidden = "forbidden";
    public const string ErrInvalidRequest = "invalid_request";
    public const string ErrSessionNotFound = "session_not_found";
    public const string ErrRateLimited = "rate_limited";
    public const string ErrServerBusy = "server_busy";
    public const string ErrRelayPaused = "relay_paused";
    public const string ErrInvalidMessage = "invalid_message";
    public const string ErrMessageTooLarge = "message_too_large";
}

/// <summary>Flat signaling envelope shared by the relay server and <c>RelayClient</c>.</summary>
public sealed class SignalMessage
{
    public string Type { get; set; } = string.Empty;
    public string? DeviceId { get; set; }
    public string? Name { get; set; }
    public string? Platform { get; set; }
    public string? Version { get; set; }
    public string? TargetId { get; set; }
    public string? RequestId { get; set; }
    public string? ControllerName { get; set; }
    public string? SessionId { get; set; }
    public string? HostName { get; set; }
    public string? Data { get; set; }
    public string? From { get; set; }
    public string? Reason { get; set; }
    public string? Code { get; set; }
    public string? Message { get; set; }
    public string? ServerName { get; set; }
    public int? ProtocolVersion { get; set; }
    public int? OnlineHosts { get; set; }
    public int? ActiveSessions { get; set; }
    public bool? SupportsP2P { get; set; }
    public bool? P2P { get; set; }
    public int? UdpPort { get; set; }
}

public static class SignalMessageSerializer
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    public static string Serialize(SignalMessage message) => JsonSerializer.Serialize(message, Options);

    public static SignalMessage? TryDeserialize(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<SignalMessage>(json, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>Binary relay framing helpers: [16-byte session GUID][opaque encrypted payload].</summary>
public static class RelayFraming
{
    public const int SessionIdLength = 16;

    public static byte[] Wrap(Guid sessionId, ReadOnlySpan<byte> payload)
    {
        var output = new byte[SessionIdLength + payload.Length];
        sessionId.TryWriteBytes(output.AsSpan(0, SessionIdLength));
        payload.CopyTo(output.AsSpan(SessionIdLength));
        return output;
    }

    public static bool TryUnwrap(ReadOnlySpan<byte> frame, out Guid sessionId, out ReadOnlySpan<byte> payload)
    {
        if (frame.Length < SessionIdLength)
        {
            sessionId = Guid.Empty;
            payload = default;
            return false;
        }

        sessionId = new Guid(frame[..SessionIdLength]);
        payload = frame[SessionIdLength..];
        return true;
    }
}
