using System.Buffers.Binary;
using System.Text;

namespace DrishtiRemote.Core.Protocol;

public enum PacketKind : byte
{
    VideoFrame = 1,
    Control = 2,
    Clipboard = 3,
    FileChunk = 4,
    ClipboardImage = 5,
    Audio = 6,
    AudioAdpcm = 7,
}

public sealed record DisplayInfo
{
    public int Index { get; set; }
    public string Name { get; set; } = string.Empty;
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public bool Primary { get; set; }

    public string Label => $"{(Primary ? "Primary" : "Display " + (Index + 1))} — {Width}×{Height}";
}

public sealed record VideoFramePacket
{
    public const byte FormatJpeg = 0;
    public const int HeaderSize = 29; // 4+4+4+4+1+4+8

    public int Width { get; init; }
    public int Height { get; init; }
    public int X { get; init; }
    public int Y { get; init; }
    public byte Format { get; init; } = FormatJpeg;
    public int FrameId { get; init; }
    public long TimestampMs { get; init; }
    public byte[] Data { get; init; } = [];

    public byte[] Encode()
    {
        if (Width <= 0 || Height <= 0)
        {
            throw new ArgumentException("Frame dimensions must be positive.");
        }

        if (Format != FormatJpeg)
        {
            throw new NotSupportedException($"Unsupported frame format {Format}.");
        }

        var output = new byte[HeaderSize + Data.Length];
        WriteTo(output);
        return output;
    }

    internal int EncodedLength => HeaderSize + Data.Length;

    internal void WriteTo(Span<byte> destination)
    {
        if (Width <= 0 || Height <= 0)
        {
            throw new ArgumentException("Frame dimensions must be positive.");
        }

        if (Format != FormatJpeg)
        {
            throw new NotSupportedException($"Unsupported frame format {Format}.");
        }

        BinaryPrimitives.WriteInt32LittleEndian(destination[0..], Width);
        BinaryPrimitives.WriteInt32LittleEndian(destination[4..], Height);
        BinaryPrimitives.WriteInt32LittleEndian(destination[8..], X);
        BinaryPrimitives.WriteInt32LittleEndian(destination[12..], Y);
        destination[16] = Format;
        BinaryPrimitives.WriteInt32LittleEndian(destination[17..], FrameId);
        BinaryPrimitives.WriteInt64LittleEndian(destination[21..], TimestampMs);
        Data.CopyTo(destination[HeaderSize..]);
    }

    public static bool TryDecode(ReadOnlySpan<byte> payload, out VideoFramePacket? frame)
    {
        frame = null;
        if (payload.Length < HeaderSize)
        {
            return false;
        }

        var width = BinaryPrimitives.ReadInt32LittleEndian(payload[0..]);
        var height = BinaryPrimitives.ReadInt32LittleEndian(payload[4..]);
        if (width <= 0 || height <= 0 || width > 32768 || height > 32768)
        {
            return false;
        }

        var x = BinaryPrimitives.ReadInt32LittleEndian(payload[8..]);
        var y = BinaryPrimitives.ReadInt32LittleEndian(payload[12..]);
        var format = payload[16];
        if (format != FormatJpeg)
        {
            return false;
        }

        var frameId = BinaryPrimitives.ReadInt32LittleEndian(payload[17..]);
        var timestamp = BinaryPrimitives.ReadInt64LittleEndian(payload[21..]);
        var data = payload[HeaderSize..].ToArray();

        frame = new VideoFramePacket
        {
            Width = width,
            Height = height,
            X = x,
            Y = y,
            Format = format,
            FrameId = frameId,
            TimestampMs = timestamp,
            Data = data,
        };
        return true;
    }
}

public sealed record FileChunkPacket
{
    public const int HeaderSize = 24; // 16-byte transfer GUID + 8-byte offset

    public Guid TransferId { get; init; }
    public long Offset { get; init; }
    public byte[] Data { get; init; } = [];

    public byte[] Encode()
    {
        if (TransferId == Guid.Empty)
        {
            throw new ArgumentException("Transfer id must not be empty.");
        }

        if (Offset < 0)
        {
            throw new ArgumentException("Offset must not be negative.");
        }

        var output = new byte[HeaderSize + Data.Length];
        WriteTo(output);
        return output;
    }

    internal int EncodedLength => HeaderSize + Data.Length;

    internal void WriteTo(Span<byte> destination)
    {
        if (TransferId == Guid.Empty)
        {
            throw new ArgumentException("Transfer id must not be empty.");
        }

        if (Offset < 0)
        {
            throw new ArgumentException("Offset must not be negative.");
        }

        TransferId.TryWriteBytes(destination[..16]);
        BinaryPrimitives.WriteInt64LittleEndian(destination[16..], Offset);
        Data.CopyTo(destination[HeaderSize..]);
    }

    public static bool TryDecode(ReadOnlySpan<byte> payload, out FileChunkPacket? chunk)
    {
        chunk = null;
        if (payload.Length < HeaderSize)
        {
            return false;
        }

        var transferId = new Guid(payload[..16]);
        var offset = BinaryPrimitives.ReadInt64LittleEndian(payload[16..]);
        if (transferId == Guid.Empty || offset < 0)
        {
            return false;
        }

        var data = payload[HeaderSize..].ToArray();
        if (data.Length == 0 || data.Length > FileTransferRules.ChunkSize)
        {
            return false;
        }

        chunk = new FileChunkPacket
        {
            TransferId = transferId,
            Offset = offset,
            Data = data,
        };
        return true;
    }
}

public abstract record SessionPacket
{
    public sealed record Video(VideoFramePacket Frame) : SessionPacket;
    public sealed record Control(ControlMessage Message) : SessionPacket;
    public sealed record ClipboardText(string Text) : SessionPacket;
    public sealed record ClipboardImage(byte[] Png) : SessionPacket;
    public sealed record Audio(byte[] Pcm) : SessionPacket;
    public sealed record AudioAdpcm(byte[] Data) : SessionPacket;
    public sealed record FileChunk(FileChunkPacket Chunk) : SessionPacket;
}

public static class SessionPacketCodec
{
    public const int MaxPlaintextBytes = 16 * 1024 * 1024;

    public static byte[] Encode(ControlMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var json = ControlMessageSerializer.SerializeToUtf8(message);
        var output = new byte[1 + json.Length];
        output[0] = (byte)PacketKind.Control;
        json.CopyTo(output.AsSpan(1));
        return output;
    }

    public static byte[] EncodeClipboard(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > MaxPlaintextBytes - 1)
        {
            throw new ArgumentException("Clipboard text is too large.", nameof(text));
        }

        var output = new byte[1 + bytes.Length];
        output[0] = (byte)PacketKind.Clipboard;
        bytes.CopyTo(output.AsSpan(1));
        return output;
    }

    public static byte[] EncodeClipboardImage(byte[] png)
    {
        ArgumentNullException.ThrowIfNull(png);
        if (!ClipboardRules.IsValidImage(png))
        {
            throw new ArgumentException("Clipboard image must be a PNG within the size limit.", nameof(png));
        }

        var output = new byte[1 + png.Length];
        output[0] = (byte)PacketKind.ClipboardImage;
        png.CopyTo(output.AsSpan(1));
        return output;
    }

    public static byte[] EncodeAudio(byte[] pcm)
    {
        ArgumentNullException.ThrowIfNull(pcm);
        if (!AudioRules.IsValidChunk(pcm))
        {
            throw new ArgumentException("Audio chunk is empty, oversized, or not aligned to 16-bit stereo frames.", nameof(pcm));
        }

        var output = new byte[1 + pcm.Length];
        output[0] = (byte)PacketKind.Audio;
        pcm.CopyTo(output.AsSpan(1));
        return output;
    }

    public static byte[] EncodeAudioAdpcm(byte[] adpcm)
    {
        ArgumentNullException.ThrowIfNull(adpcm);
        if (!AudioAdpcmCodec.IsValidEncodedChunk(adpcm))
        {
            throw new ArgumentException("Audio ADPCM chunk is not a valid compressed block.", nameof(adpcm));
        }

        var output = new byte[1 + adpcm.Length];
        output[0] = (byte)PacketKind.AudioAdpcm;
        adpcm.CopyTo(output.AsSpan(1));
        return output;
    }

    public static byte[] Encode(VideoFramePacket frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var output = new byte[1 + frame.EncodedLength];
        output[0] = (byte)PacketKind.VideoFrame;
        frame.WriteTo(output.AsSpan(1));
        return output;
    }

    public static byte[] Encode(FileChunkPacket chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        var output = new byte[1 + chunk.EncodedLength];
        output[0] = (byte)PacketKind.FileChunk;
        chunk.WriteTo(output.AsSpan(1));
        return output;
    }

    public static SessionPacket? Decode(ReadOnlySpan<byte> plaintext)
    {
        if (plaintext.Length < 1 || plaintext.Length > MaxPlaintextBytes)
        {
            return null;
        }

        var kind = (PacketKind)plaintext[0];
        var payload = plaintext[1..];
        switch (kind)
        {
            case PacketKind.Control:
                var control = ControlMessageSerializer.Deserialize(payload);
                return control is null ? null : new SessionPacket.Control(control);

            case PacketKind.Clipboard:
                return new SessionPacket.ClipboardText(Encoding.UTF8.GetString(payload));

            case PacketKind.ClipboardImage:
                var png = payload.ToArray();
                return ClipboardRules.IsValidImage(png) ? new SessionPacket.ClipboardImage(png) : null;

            case PacketKind.Audio:
                if (!AudioRules.IsValidChunk(payload))
                {
                    return null;
                }

                return new SessionPacket.Audio(payload.ToArray());

            case PacketKind.AudioAdpcm:
                if (!AudioAdpcmCodec.IsValidEncodedChunk(payload))
                {
                    return null;
                }

                return new SessionPacket.AudioAdpcm(payload.ToArray());

            case PacketKind.VideoFrame:
                return VideoFramePacket.TryDecode(payload, out var frame) && frame is not null
                    ? new SessionPacket.Video(frame)
                    : null;

            case PacketKind.FileChunk:
                return FileChunkPacket.TryDecode(payload, out var chunk) && chunk is not null
                    ? new SessionPacket.FileChunk(chunk)
                    : null;

            default:
                return null;
        }
    }
}
