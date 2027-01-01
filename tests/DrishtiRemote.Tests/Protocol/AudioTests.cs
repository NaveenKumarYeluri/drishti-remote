using System.Buffers.Binary;
using DrishtiRemote.Core.Platform;
using DrishtiRemote.Core.Protocol;

namespace DrishtiRemote.Tests.Protocol;

public class AudioTests
{
    private static byte[] FloatFrames(params (float Left, float Right)[] frames)
    {
        var buffer = new byte[frames.Length * 8];
        for (var i = 0; i < frames.Length; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(i * 8), frames[i].Left);
            BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(i * 8 + 4), frames[i].Right);
        }

        return buffer;
    }

    private static byte[] Int16Frames(params (short Left, short Right)[] frames)
    {
        var buffer = new byte[frames.Length * 4];
        for (var i = 0; i < frames.Length; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(i * 4), frames[i].Left);
            BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(i * 4 + 2), frames[i].Right);
        }

        return buffer;
    }

    private static byte[] Int24Frames(params (int Left, int Right)[] frames)
    {
        static void Write24(byte[] buffer, int offset, int value)
        {
            buffer[offset] = (byte)(value & 0xFF);
            buffer[offset + 1] = (byte)((value >> 8) & 0xFF);
            buffer[offset + 2] = (byte)((value >> 16) & 0xFF);
        }

        var buffer = new byte[frames.Length * 6];
        for (var i = 0; i < frames.Length; i++)
        {
            Write24(buffer, i * 6, frames[i].Left);
            Write24(buffer, i * 6 + 3, frames[i].Right);
        }

        return buffer;
    }

    private static short[] Shorts(byte[] pcm)
    {
        Assert.Equal(0, pcm.Length % 2);
        var samples = new short[pcm.Length / 2];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i * 2));
        }

        return samples;
    }

    [Fact]
    public void AudioRules_WireFormatConstants()
    {
        Assert.Equal(48000, AudioRules.SampleRate);
        Assert.Equal(2, AudioRules.Channels);
        Assert.Equal(16, AudioRules.BitsPerSample);
        Assert.Equal(4, AudioRules.FrameBytes);
        Assert.Equal(3840, AudioRules.ChunkBytes);
        Assert.Equal(AudioRules.BytesPerSecond * 20 / 1000, AudioRules.ChunkBytes);
        Assert.Equal(16 * 1024, AudioRules.MaxChunkBytes);
        Assert.Equal(80, AudioRules.DefaultVolume);
    }

    [Fact]
    public void AudioRules_ValidChunkCheck()
    {
        Assert.True(AudioRules.IsValidChunk(new byte[AudioRules.ChunkBytes]));
        Assert.True(AudioRules.IsValidChunk(new byte[4]));
        Assert.True(AudioRules.IsValidChunk(new byte[AudioRules.MaxChunkBytes]));
        Assert.False(AudioRules.IsValidChunk([]));
        Assert.False(AudioRules.IsValidChunk(new byte[2]));
        Assert.False(AudioRules.IsValidChunk(new byte[AudioRules.ChunkBytes + 2]));
        Assert.False(AudioRules.IsValidChunk(new byte[AudioRules.MaxChunkBytes + 4]));
    }

    [Fact]
    public void AudioPacket_RoundTripsThroughCodec()
    {
        var pcm = FakeChunk();
        var encoded = SessionPacketCodec.EncodeAudio(pcm);
        Assert.Equal((byte)PacketKind.Audio, encoded[0]);
        Assert.Equal(pcm.Length + 1, encoded.Length);

        var decoded = Assert.IsType<SessionPacket.Audio>(SessionPacketCodec.Decode(encoded));
        Assert.Equal(pcm, decoded.Pcm);
    }

    [Fact]
    public void AudioPacket_EncodeRejectsInvalidChunks()
    {
        Assert.Throws<ArgumentNullException>(() => SessionPacketCodec.EncodeAudio(null!));
        Assert.Throws<ArgumentException>(() => SessionPacketCodec.EncodeAudio([]));
        Assert.Throws<ArgumentException>(() => SessionPacketCodec.EncodeAudio(new byte[3]));
        Assert.Throws<ArgumentException>(() => SessionPacketCodec.EncodeAudio(new byte[AudioRules.MaxChunkBytes + 4]));
    }

    [Fact]
    public void AudioPacket_DecodeRejectsInvalidChunks()
    {
        Assert.Null(SessionPacketCodec.Decode([(byte)PacketKind.Audio]));
        Assert.Null(SessionPacketCodec.Decode([(byte)PacketKind.Audio, 1, 2]));
        Assert.Null(SessionPacketCodec.Decode([(byte)PacketKind.Audio, 1, 2, 3, 4, 5]));

        var oversized = new byte[1 + AudioRules.MaxChunkBytes + 4];
        oversized[0] = (byte)PacketKind.Audio;
        Assert.Null(SessionPacketCodec.Decode(oversized));
    }

    [Fact]
    public void SessionInfo_SupportsAudio_RoundTrips()
    {
        var message = new ControlMessage
        {
            Type = ControlTypes.SessionInfo,
            HostName = "Studio PC",
            SupportsAudio = true,
            AudioCodec = AudioAdpcmCodec.CodecAdpcm,
        };

        var json = ControlMessageSerializer.Serialize(message);
        Assert.Contains("\"supportsAudio\":true", json);
        Assert.Contains("\"audioCodec\":\"adpcm\"", json);
        var decoded = ControlMessageSerializer.Deserialize(json);
        Assert.NotNull(decoded);
        Assert.True(decoded!.SupportsAudio);
        Assert.Equal(AudioAdpcmCodec.CodecAdpcm, decoded.AudioCodec);

        var legacy = ControlMessageSerializer.Deserialize("{\"type\":\"session_info\",\"hostName\":\"Old PC\"}");
        Assert.NotNull(legacy);
        Assert.Null(legacy!.SupportsAudio);
        Assert.Null(legacy.AudioCodec);
    }

    [Fact]
    public void AudioAdpcmCodec_KnownVectorEncodesAndDecodesIdentically()
    {
        var pcm = Convert.FromHexString("000018fce8030cfed0070000b80bf401d007e803e803dc050000d00718fcc409");
        var expectedAdpcm = Convert.FromHexString("080000000000000018fc00007777e70e77777707");
        var expectedDecoded = Convert.FromHexString("000018fc0b0023fc290041fc680080fcf00008fd15022dfef2ffa40027fcf105");

        var encoded = AudioAdpcmCodec.EncodeChunk(pcm);
        Assert.Equal(expectedAdpcm, encoded);
        Assert.True(AudioAdpcmCodec.IsValidEncodedChunk(encoded));
        Assert.Equal(expectedDecoded, AudioAdpcmCodec.DecodeChunk(encoded));
    }

    [Fact]
    public void AudioAdpcmCodec_CompressesStereoChunkAndRoundTripsWithinError()
    {
        var pcm = new byte[AudioRules.ChunkBytes];
        for (var frame = 0; frame < AudioRules.ChunkBytes / AudioRules.FrameBytes; frame++)
        {
            var left = (short)Math.Round(12000 * Math.Sin(2 * Math.PI * frame / 50));
            var right = (short)Math.Round(9000 * Math.Cos(2 * Math.PI * frame / 80));
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(frame * 4), left);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(frame * 4 + 2), right);
        }

        var encoded = AudioAdpcmCodec.EncodeChunk(pcm);
        Assert.Equal(972, encoded.Length);
        Assert.InRange(pcm.Length / (double)encoded.Length, 3.9, 4.1);
        Assert.True(AudioAdpcmCodec.IsValidEncodedChunk(encoded));

        var decoded = AudioAdpcmCodec.DecodeChunk(encoded);
        Assert.NotNull(decoded);
        Assert.Equal(pcm.Length, decoded!.Length);
        long totalError = 0;
        for (var i = 0; i < pcm.Length; i += 2)
        {
            var originalSample = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i));
            var decodedSample = BinaryPrimitives.ReadInt16LittleEndian(decoded.AsSpan(i));
            totalError += Math.Abs(originalSample - decodedSample);
        }

        var meanError = totalError / (pcm.Length / 2.0);
        Assert.InRange(meanError, 0, 500);
    }

    [Fact]
    public void AudioAdpcmPacket_RoundTripsAndRejectsInvalidBlocks()
    {
        var pcm = new byte[AudioRules.ChunkBytes];
        for (var i = 0; i < pcm.Length; i += 2)
        {
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i), (short)((i * 37) % 8000 - 4000));
        }

        var adpcm = AudioAdpcmCodec.EncodeChunk(pcm);
        var packet = SessionPacketCodec.EncodeAudioAdpcm(adpcm);
        Assert.Equal((byte)PacketKind.AudioAdpcm, packet[0]);
        var decoded = Assert.IsType<SessionPacket.AudioAdpcm>(SessionPacketCodec.Decode(packet));
        Assert.Equal(adpcm, decoded.Data);

        Assert.Throws<ArgumentException>(() => AudioAdpcmCodec.EncodeChunk([]));
        Assert.Throws<ArgumentException>(() => AudioAdpcmCodec.EncodeChunk(new byte[3]));
        Assert.Throws<ArgumentException>(() => AudioAdpcmCodec.EncodeChunk(new byte[AudioRules.MaxChunkBytes + 4]));
        Assert.Throws<ArgumentNullException>(() => SessionPacketCodec.EncodeAudioAdpcm(null!));
        Assert.Throws<ArgumentException>(() => SessionPacketCodec.EncodeAudioAdpcm([1, 2, 3]));
        Assert.Null(AudioAdpcmCodec.DecodeChunk([]));
        Assert.Null(AudioAdpcmCodec.DecodeChunk(new byte[12]));
        Assert.Null(SessionPacketCodec.Decode([(byte)PacketKind.AudioAdpcm, 1, 2, 3]));

        var badStep = (byte[])adpcm.Clone();
        badStep[6] = 99;
        Assert.Null(AudioAdpcmCodec.DecodeChunk(badStep));
        Assert.Null(SessionPacketCodec.Decode([(byte)PacketKind.AudioAdpcm, .. badStep]));
    }

    [Fact]
    public void Converter_Float48kStereo_ConvertsToPcm16WithExpectedValues()
    {
        var converter = new AudioPcmConverter(new AudioInputFormat(48000, 2, 32, IsFloat: true));
        var input = FloatFrames((0.0f, 0.5f), (0.25f, -0.5f), (-1.0f, 1.0f));

        var output = converter.Convert(input);

        // Linear interpolation is delayed by one input frame by design.
        Assert.Equal(new short[] { 0, 16384, 8192, -16384 }, Shorts(output));
    }

    [Fact]
    public void Converter_Int16Stereo_PassesSamplesThrough()
    {
        var converter = new AudioPcmConverter(new AudioInputFormat(48000, 2, 16, IsFloat: false));
        var input = Int16Frames((1000, -1000), (2000, -2000), (3000, -3000));

        var output = converter.Convert(input);

        Assert.Equal(new short[] { 1000, -1000, 2000, -2000 }, Shorts(output));
    }

    [Fact]
    public void Converter_Int24Stereo_DecodesScaledSamples()
    {
        var converter = new AudioPcmConverter(new AudioInputFormat(48000, 2, 24, IsFloat: false));
        var input = Int24Frames((0x400000, -0x400000), (0x200000, -0x200000));

        var output = converter.Convert(input);

        Assert.Equal(new short[] { 16384, -16384 }, Shorts(output));
    }

    [Fact]
    public void Converter_MonoInput_DuplicatesChannelToStereo()
    {
        var converter = new AudioPcmConverter(new AudioInputFormat(48000, 1, 32, IsFloat: true));
        var buffer = new byte[8];
        BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(0), 0.25f);
        BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(4), -0.25f);

        var output = converter.Convert(buffer);

        Assert.Equal(new short[] { 8192, 8192 }, Shorts(output));
    }

    [Fact]
    public void Converter_ClampsOutOfRangeAndNonFiniteSamples()
    {
        var converter = new AudioPcmConverter(new AudioInputFormat(48000, 2, 32, IsFloat: true));
        var input = FloatFrames((2.0f, float.NaN), (0f, 0f));

        var output = converter.Convert(input);

        Assert.Equal(new short[] { 32767, 0 }, Shorts(output));
    }

    [Fact]
    public void Converter_Resamples96kTo48kAtHalfRate()
    {
        var converter = new AudioPcmConverter(new AudioInputFormat(96000, 2, 32, IsFloat: true));
        var frames = new (float, float)[6];
        Array.Fill(frames, (0.25f, 0.25f));

        var output = converter.Convert(FloatFrames(frames));

        Assert.Equal(3 * AudioRules.FrameBytes, output.Length);
        Assert.All(Shorts(output), sample => Assert.Equal(8192, sample));
    }

    [Fact]
    public void Converter_Resamples44100To48kWithSteadyOutputRate()
    {
        var converter = new AudioPcmConverter(new AudioInputFormat(44100, 2, 16, IsFloat: false));
        var frames = new (short, short)[4410];
        Array.Fill(frames, ((short)16384, (short)-16384));

        var output = converter.Convert(Int16Frames(frames));

        Assert.Equal(0, output.Length % AudioRules.FrameBytes);
        var outputFrames = output.Length / AudioRules.FrameBytes;
        Assert.InRange(outputFrames, 4780, 4810);
        var samples = Shorts(output);
        Assert.All(samples, sample => Assert.InRange(Math.Abs((int)sample), 16380, 16388));
        Assert.Contains(samples, sample => sample < 0);
    }

    [Fact]
    public void Converter_IgnoresTrailingPartialFrame()
    {
        var converter = new AudioPcmConverter(new AudioInputFormat(48000, 2, 16, IsFloat: false));
        var input = Int16Frames((111, 222), (333, 444));
        var padded = new byte[input.Length + 3];
        input.CopyTo(padded, 0);
        padded[^1] = 0x7F;

        var output = converter.Convert(padded);

        Assert.Equal(new short[] { 111, 222 }, Shorts(output));
    }

    [Fact]
    public void Converter_EmptyOrTooShortInput_ReturnsEmpty()
    {
        var converter = new AudioPcmConverter(new AudioInputFormat(48000, 2, 16, IsFloat: false));
        Assert.Empty(converter.Convert([]));
        Assert.Empty(converter.Convert(new byte[3]));
    }

    [Theory]
    [InlineData(0, 2, 16, false)]
    [InlineData(384001, 2, 16, false)]
    [InlineData(48000, 0, 16, false)]
    [InlineData(48000, 17, 16, false)]
    public void Converter_RejectsOutOfRangeFormats(int rate, int channels, int bits, bool isFloat)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new AudioPcmConverter(new AudioInputFormat(rate, channels, bits, isFloat)));
    }

    [Theory]
    [InlineData(48000, 2, 16, true)]
    [InlineData(48000, 2, 8, false)]
    [InlineData(48000, 2, 64, false)]
    public void Converter_RejectsUnsupportedSampleEncodings(int rate, int channels, int bits, bool isFloat)
    {
        Assert.Throws<ArgumentException>(() =>
            new AudioPcmConverter(new AudioInputFormat(rate, channels, bits, isFloat)));
    }

    private static byte[] FakeChunk()
    {
        var pcm = new byte[AudioRules.ChunkBytes];
        for (var i = 0; i < pcm.Length; i++)
        {
            pcm[i] = (byte)(i * 31);
        }

        return pcm;
    }
}
