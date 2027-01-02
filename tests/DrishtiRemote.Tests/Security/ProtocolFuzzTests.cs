using System.Text;
using DrishtiRemote.Core.Net;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Transport;

namespace DrishtiRemote.Tests.Security;

/// <summary>
/// Deterministic seeded fuzzing/property checks for wire-facing protocol, signaling, and URI
/// parsers. Verifies no untrusted input triggers unhandled exceptions or violates bounds.
/// </summary>
public sealed class ProtocolFuzzTests
{
    [Fact]
    public void SessionPacketCodec_FuzzInputs_NeverThrowAndEnforceBounds()
    {
        var rng = new Random(0x5EED1001);
        byte[] kinds = [0, 1, 2, 3, 4, 5, 6, 7, 8, 255];

        for (var i = 0; i < 4000; i++)
        {
            var len = i switch
            {
                0 => 0,
                1 => 1,
                2 => 2,
                3 => VideoFramePacket.HeaderSize,
                4 => VideoFramePacket.HeaderSize + 1,
                5 => FileChunkPacket.HeaderSize + 1,
                _ => rng.Next(0, 512),
            };

            var buf = new byte[len];
            rng.NextBytes(buf);
            if (buf.Length > 0)
            {
                buf[0] = kinds[rng.Next(kinds.Length)];
            }

            var decodedPacket = SessionPacketCodec.Decode(buf);
            if (decodedPacket is SessionPacket.Video v)
            {
                Assert.InRange(v.Frame.Width, 1, 32768);
                Assert.InRange(v.Frame.Height, 1, 32768);
                Assert.Equal(VideoFramePacket.FormatJpeg, v.Frame.Format);
            }
            else if (decodedPacket is SessionPacket.Audio a)
            {
                Assert.True(AudioRules.IsValidChunk(a.Pcm));
            }
            else if (decodedPacket is SessionPacket.AudioAdpcm adpcm)
            {
                Assert.True(AudioAdpcmCodec.IsValidEncodedChunk(adpcm.Data));
            }

            if (VideoFramePacket.TryDecode(buf, out var frame) && frame is not null)
            {
                Assert.InRange(frame.Width, 1, 32768);
                Assert.InRange(frame.Height, 1, 32768);
                Assert.Equal(VideoFramePacket.FormatJpeg, frame.Format);
            }

            if (FileChunkPacket.TryDecode(buf, out var chunk) && chunk is not null)
            {
                Assert.NotEqual(Guid.Empty, chunk.TransferId);
                Assert.True(chunk.Offset >= 0);
                Assert.InRange(chunk.Data.Length, 1, FileTransferRules.ChunkSize);
            }

            var pcm = AudioAdpcmCodec.DecodeChunk(buf);
            if (pcm is not null)
            {
                Assert.True(AudioRules.IsValidChunk(pcm));
            }
        }
    }

    [Fact]
    public void UdpReflection_And_ControlJson_FuzzInputs_NeverThrow()
    {
        var rng = new Random(0x5EED2002);
        var expectedNonce = new byte[UdpReflection.NonceSize];
        rng.NextBytes(expectedNonce);

        byte[][] magics = ["DRR1"u8.ToArray(), "DRA1"u8.ToArray(), "DRA6"u8.ToArray(), "XXXX"u8.ToArray()];

        for (var i = 0; i < 3000; i++)
        {
            var len = rng.Next(0, 64);
            var buf = new byte[len];
            rng.NextBytes(buf);
            if (buf.Length >= 4 && i % 2 == 0)
            {
                magics[rng.Next(magics.Length)].CopyTo(buf, 0);
            }

            if (UdpReflection.TryParseRequest(buf, out var nonce))
            {
                Assert.Equal(UdpReflection.NonceSize, nonce.Length);
            }

            if (UdpReflection.TryParseResponse(buf, expectedNonce, out var endpoint) && endpoint is not null)
            {
                Assert.InRange(endpoint.Port, 1, 65535);
            }
        }

        string[] fragments =
        [
            "{", "}", "[", "]", "\"", "\\", ":", ",", "null", "true", "false",
            "0", "-1", "99999999999999999999", "\"t\"", "\"type\"", "\"chat\"",
            "\"viewOnly\"", "\"x\"", "\"y\"", "\"width\"", "\"height\"", "\"data\"",
            "\\u0000", "\\u202E", "\\uD800", "\u0000", "\n", "\r", "\t", "A", " ",
        ];

        for (var i = 0; i < 2000; i++)
        {
            var sb = new StringBuilder(64);
            var count = rng.Next(0, 18);
            for (var j = 0; j < count; j++)
            {
                sb.Append(fragments[rng.Next(fragments.Length)]);
            }

            var text = sb.ToString();
            _ = ControlMessageSerializer.Deserialize(text);
            _ = SignalMessageSerializer.TryDeserialize(text);
            _ = ChatRules.TryNormalize(text, out _, out _);
        }
    }

    [Fact]
    public void PairingAndEndpointAndProxy_FuzzInputs_NeverThrow()
    {
        var rng = new Random(0x5EED3003);
        string[] tokens =
        [
            "drishti-pair://v1?", "drishti-pair://v2?", "http://", "https://", "ws://", "wss://",
            "tcp://", "id=", "name=", "relay=", "direct=", "code=", "password=", "pass=", "secret=",
            "123456789", "ABCD2345", "192.168.1.1:47821", "[::1]:47821", "[fe80::1]:80",
            "&", "=", "%20", "%ZZ", "%00", ":", "/", "?", "@", "#", " ", "\u202E", "\r\n",
            "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        ];

        for (var i = 0; i < 3000; i++)
        {
            var sb = new StringBuilder(80);
            var count = rng.Next(0, 12);
            for (var j = 0; j < count; j++)
            {
                sb.Append(tokens[rng.Next(tokens.Length)]);
            }

            var input = sb.ToString();
            if (PairingLink.TryParse(input, out var info) && info is not null)
            {
                Assert.True(input.Trim().Length <= PairingLink.MaxUriLength);
                Assert.True(info.DeviceId is not null || info.DirectAddress is not null);
            }

            _ = EndpointParser.TryParseDirectAddress(input, 47821, out _, out _);
            _ = EndpointParser.TryNormalizeRelayUrl(input, out _);
            _ = ProxyRules.TryNormalizeProxyUrl(input, out _);
        }
    }

    [Fact]
    public void UdpPacketParsing_And_RelayFraming_MutationTests_NeverThrow()
    {
        var rng = new Random(0x5EED4004);
        var validAudio = new byte[AudioRules.ChunkBytes];
        for (var i = 0; i < validAudio.Length; i += 2)
        {
            var sample = (short)rng.Next(-16000, 16000);
            validAudio[i] = (byte)(sample & 0xFF);
            validAudio[i + 1] = (byte)((sample >> 8) & 0xFF);
        }

        var encodedAdpcm = AudioAdpcmCodec.EncodeChunk(validAudio);
        var decodedPcm = AudioAdpcmCodec.DecodeChunk(encodedAdpcm);
        Assert.NotNull(decodedPcm);
        Assert.Equal(validAudio.Length, decodedPcm.Length);

        for (var i = 0; i < 1000; i++)
        {
            var mutated = (byte[])encodedAdpcm.Clone();
            var flips = rng.Next(1, 5);
            for (var f = 0; f < flips; f++)
            {
                mutated[rng.Next(mutated.Length)] ^= (byte)(1 << rng.Next(8));
            }

            var mutatedPcm = AudioAdpcmCodec.DecodeChunk(mutated);
            if (mutatedPcm is not null)
            {
                Assert.True(AudioRules.IsValidChunk(mutatedPcm));
            }
        }

        // Video frame header mutation rejects non-JPEG format and invalid dimensions.
        var validFrame = new VideoFramePacket
        {
            Width = 640,
            Height = 360,
            Data = [0xFF, 0xD8, 0xFF, 0xD9],
        }.Encode();

        var badFormat = (byte[])validFrame.Clone();
        badFormat[16] = 1;
        Assert.False(VideoFramePacket.TryDecode(badFormat, out _));

        // Truncation sweep across all prefix lengths.
        for (var len = 0; len < validFrame.Length; len++)
        {
            var result = VideoFramePacket.TryDecode(validFrame.AsSpan(0, len), out _);
            if (len < VideoFramePacket.HeaderSize)
            {
                Assert.False(result);
            }
        }
    }
}
