using System.Text;
using DrishtiRemote.Core.Protocol;

namespace DrishtiRemote.Tests.Protocol;

public class SessionPacketTests
{
    [Fact]
    public void ControlMessage_RoundTripsAndOmitsNulls()
    {
        var message = new ControlMessage
        {
            Type = ControlTypes.MouseButton,
            Button = MouseButtons.Left,
            Down = true,
            Nx = 0.25,
            Ny = 0.75,
        };

        var json = ControlMessageSerializer.Serialize(message);
        var decoded = ControlMessageSerializer.Deserialize(json);

        Assert.NotNull(decoded);
        Assert.Equal(ControlTypes.MouseButton, decoded!.Type);
        Assert.Equal(MouseButtons.Left, decoded.Button);
        Assert.True(decoded.Down);
        Assert.Equal(0.25, decoded.Nx);
        Assert.Equal(0.75, decoded.Ny);
        Assert.DoesNotContain("text", json);
        Assert.DoesNotContain("\"Vk\"", json);
    }

    [Fact]
    public void ControlMessage_DeserializationIsCaseInsensitiveAndTolerant()
    {
        var decoded = ControlMessageSerializer.Deserialize("{\"Type\":\"ping\",\"ID\":7,\"timestampMs\":123}");
        Assert.NotNull(decoded);
        Assert.Equal("ping", decoded!.Type);
        Assert.Equal(7, decoded.Id);
        Assert.Equal(123, decoded.TimestampMs);
    }

    [Fact]
    public void ControlMessage_InvalidJson_ReturnsNull()
    {
        Assert.Null(ControlMessageSerializer.Deserialize("{not json"));
    }

    [Fact]
    public void SessionInfo_PreservesDisplays()
    {
        var message = new ControlMessage
        {
            Type = ControlTypes.SessionInfo,
            HostName = "Studio PC",
            ProtocolVersion = 1,
            SupportsClipboard = true,
            Displays =
            [
                new DisplayInfo { Index = 0, Name = "DISPLAY1", X = 0, Y = 0, Width = 1920, Height = 1080, Primary = true },
                new DisplayInfo { Index = 1, Name = "DISPLAY2", X = 1920, Y = 0, Width = 2560, Height = 1440, Primary = false },
            ],
        };

        var decoded = ControlMessageSerializer.Deserialize(ControlMessageSerializer.Serialize(message));

        Assert.NotNull(decoded);
        Assert.Equal("Studio PC", decoded!.HostName);
        Assert.Equal(2, decoded.Displays!.Count);
        Assert.Equal(2560, decoded.Displays[1].Width);
        Assert.Equal(1920, decoded.Displays[1].X);
        Assert.True(decoded.SupportsClipboard);
    }

    [Fact]
    public void VideoFrame_RoundTrips()
    {
        var frame = new VideoFramePacket
        {
            Width = 1280,
            Height = 720,
            X = -1920,
            Y = 0,
            FrameId = 42,
            TimestampMs = 123456789,
            Data = [0xFF, 0xD8, 0x01, 0x02, 0xFF, 0xD9],
        };

        var encoded = frame.Encode();
        Assert.Equal(VideoFramePacket.HeaderSize + frame.Data.Length, encoded.Length);
        Assert.True(VideoFramePacket.TryDecode(encoded, out var decoded));

        Assert.NotNull(decoded);
        Assert.Equal(frame.Width, decoded!.Width);
        Assert.Equal(frame.Height, decoded.Height);
        Assert.Equal(frame.X, decoded.X);
        Assert.Equal(frame.FrameId, decoded.FrameId);
        Assert.Equal(frame.TimestampMs, decoded.TimestampMs);
        Assert.Equal(frame.Data, decoded.Data);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(VideoFramePacket.HeaderSize - 1)]
    public void VideoFrame_TruncatedPayload_IsRejected(int length)
    {
        Assert.False(VideoFramePacket.TryDecode(new byte[length], out var frame));
        Assert.Null(frame);
    }

    [Fact]
    public void VideoFrame_InvalidDimensions_AreRejected()
    {
        var encoded = new VideoFramePacket { Width = 100, Height = 100, Data = [1, 2, 3] }.Encode();
        encoded[0] = 0;
        encoded[1] = 0;
        encoded[2] = 0;
        encoded[3] = 0;

        Assert.False(VideoFramePacket.TryDecode(encoded, out _));
    }

    [Fact]
    public void SessionPacketCodec_ControlRoundTrip()
    {
        var message = new ControlMessage { Type = ControlTypes.Text, Text = "नमस्ते दृष्टि 👋" };
        var packet = SessionPacketCodec.Decode(SessionPacketCodec.Encode(message));

        var control = Assert.IsType<SessionPacket.Control>(packet);
        Assert.Equal("नमस्ते दृष्टि 👋", control.Message.Text);
    }

    [Fact]
    public void SessionPacketCodec_ClipboardRoundTrip()
    {
        var packet = SessionPacketCodec.Decode(SessionPacketCodec.EncodeClipboard("clipboard text ✓"));
        var clipboard = Assert.IsType<SessionPacket.ClipboardText>(packet);
        Assert.Equal("clipboard text ✓", clipboard.Text);
    }

    [Fact]
    public void SessionPacketCodec_VideoRoundTrip()
    {
        var frame = new VideoFramePacket { Width = 64, Height = 32, FrameId = 1, Data = [1, 2, 3, 4] };
        var packet = SessionPacketCodec.Decode(SessionPacketCodec.Encode(frame));

        var video = Assert.IsType<SessionPacket.Video>(packet);
        Assert.Equal(64, video.Frame.Width);
        Assert.Equal([1, 2, 3, 4], video.Frame.Data);
    }

    [Fact]
    public void SessionPacketCodec_UnknownKindOrEmpty_ReturnsNull()
    {
        Assert.Null(SessionPacketCodec.Decode(ReadOnlySpan<byte>.Empty));
        Assert.Null(SessionPacketCodec.Decode(new byte[] { 99, 1, 2, 3 }));
        Assert.Null(SessionPacketCodec.Decode([(byte)PacketKind.Control]));
        Assert.Null(SessionPacketCodec.Decode([(byte)PacketKind.VideoFrame, 1, 2, 3]));
    }

    [Fact]
    public void SessionPacketCodec_ClipboardPayloadContainsUtf8()
    {
        var encoded = SessionPacketCodec.EncodeClipboard("abc");
        Assert.Equal((byte)PacketKind.Clipboard, encoded[0]);
        Assert.Equal("abc", Encoding.UTF8.GetString(encoded.AsSpan(1)));
    }

    [Fact]
    public void SessionPacketCodec_ClipboardImageRoundTrip()
    {
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3 };
        var encoded = SessionPacketCodec.EncodeClipboardImage(png);

        Assert.Equal((byte)PacketKind.ClipboardImage, encoded[0]);
        var packet = SessionPacketCodec.Decode(encoded);
        var image = Assert.IsType<SessionPacket.ClipboardImage>(packet);
        Assert.Equal(png, image.Png);

        Assert.Null(SessionPacketCodec.Decode([(byte)PacketKind.ClipboardImage, 1, 2, 3]));
        Assert.Throws<ArgumentException>(() => SessionPacketCodec.EncodeClipboardImage([1, 2, 3]));
    }
}
