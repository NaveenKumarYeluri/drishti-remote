using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DrishtiRemote.Core.Protocol;

/// <summary>Well-known values for <see cref="ControlMessage.Type"/>.</summary>
public static class ControlTypes
{
    // Controller -> Host
    public const string Hello = "hello";
    public const string SelectDisplay = "select_display";
    public const string SetStream = "set_stream";
    public const string MouseMove = "mouse_move";
    public const string MouseButton = "mouse_button";
    public const string MouseWheel = "mouse_wheel";
    public const string Key = "key";
    public const string Text = "text";
    public const string ClipboardGet = "clipboard_get";
    public const string ClipboardSet = "clipboard_set";
    public const string Ping = "ping";
    public const string Disconnect = "disconnect";
    public const string FileStart = "file_start";
    public const string FileComplete = "file_complete";
    public const string FileCancel = "file_cancel";

    // Controller <-> Host: encrypted in-session chat
    public const string Chat = "chat";

    // Host -> Controller
    public const string Accepted = "accepted";
    public const string Rejected = "rejected";
    public const string SessionInfo = "session_info";
    public const string Pong = "pong";
    public const string Clipboard = "clipboard";
    public const string Notice = "notice";
    public const string Error = "error";
    public const string FileAccept = "file_accept";
    public const string FileDone = "file_done";
    public const string FileError = "file_error";

    // Host -> Controller: host-initiated file transfer
    public const string HostFileStart = "host_file_start";
    public const string HostFileComplete = "host_file_complete";
    public const string HostFileCancel = "host_file_cancel";

    // Controller -> Host: responses to a host-initiated file transfer
    public const string HostFileAccept = "host_file_accept";
    public const string HostFileReject = "host_file_reject";
    public const string HostFileDone = "host_file_done";
    public const string HostFileError = "host_file_error";

    public const string AuthCode = "code";
    public const string AuthPassword = "password";
}

/// <summary>Text clipboard packet kind for <see cref="ControlTypes.Clipboard"/> (packet kind 3 is the binary form).</summary>
public static class MouseButtons
{
    public const string Left = "left";
    public const string Right = "right";
    public const string Middle = "middle";
}

/// <summary>
/// A flat, nullable-field control DTO used for every JSON control message. Keeping one
/// serializer-friendly shape makes the wire format tolerant of additive fields across versions.
/// </summary>
public sealed class ControlMessage
{
    public string Type { get; set; } = string.Empty;

    // hello / session_info / generic identity
    public string? Name { get; set; }
    public string? Version { get; set; }
    public string? HostName { get; set; }
    public string? Platform { get; set; }
    public string? Auth { get; set; }

    // session_info
    public List<DisplayInfo>? Displays { get; set; }
    public bool? ViewOnly { get; set; }
    public bool? SupportsClipboard { get; set; }
    public bool? SupportsFileTransfer { get; set; }
    public bool? SupportsAudio { get; set; }
    public string? AudioCodec { get; set; }
    public int? ProtocolVersion { get; set; }

    // display + stream control
    public int? Display { get; set; }
    public int? MaxFps { get; set; }
    public int? Quality { get; set; }
    public double? Scale { get; set; }
    public bool? Paused { get; set; }

    // input
    public double? Nx { get; set; }
    public double? Ny { get; set; }
    public string? Button { get; set; }
    public bool? Down { get; set; }
    public int? Vk { get; set; }
    public bool? Extended { get; set; }
    public string? Text { get; set; }
    public int? Delta { get; set; }

    // ping / pong
    public int? Id { get; set; }
    public long? TimestampMs { get; set; }
    public long? HostTimeMs { get; set; }

    // clipboard / notice / error / rejection
    public string? Reason { get; set; }
    public string? Message { get; set; }
    public string? Level { get; set; }

    // file transfer
    public string? TransferId { get; set; }
    public string? FileName { get; set; }
    public long? FileSize { get; set; }
    public string? ResumeKey { get; set; }
    public long? ResumeOffset { get; set; }

    // clipboard file sync (file_start / host_file_start): files of one copy batch share ClipboardGroup
    public string? ClipboardGroup { get; set; }
    public bool? ClipboardLast { get; set; }

    // in-session chat (chat)
    public string? ChatText { get; set; }
}

public static class ControlMessageSerializer
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    public static byte[] SerializeToUtf8(ControlMessage message) => JsonSerializer.SerializeToUtf8Bytes(message, Options);

    public static string Serialize(ControlMessage message) => JsonSerializer.Serialize(message, Options);

    public static ControlMessage? Deserialize(ReadOnlySpan<byte> utf8)
    {
        try
        {
            return JsonSerializer.Deserialize<ControlMessage>(utf8, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static ControlMessage? Deserialize(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<ControlMessage>(json, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
