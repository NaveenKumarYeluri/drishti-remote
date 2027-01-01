using System.Buffers.Binary;

namespace DrishtiRemote.Core.Protocol;

/// <summary>
/// IMA ADPCM compression for host-to-controller audio chunks (4:1 vs 16-bit PCM). Each packet is
/// an independently decodable block of 48 kHz stereo frames. Negotiated through the controller
/// hello and <c>session_info.audioCodec</c>; peers that do not advertise support keep receiving
/// legacy PCM packets.
/// </summary>
public static class AudioAdpcmCodec
{
    public const string CodecPcm = "pcm";
    public const string CodecAdpcm = "adpcm";
    public const int HeaderBytes = 12;
    public const int MinFrames = 1;
    public const int MaxFrames = AudioRules.MaxChunkBytes / AudioRules.FrameBytes;
    public const int MaxEncodedBytes = HeaderBytes + 2 * (MaxFrames / 2);

    private static readonly int[] StepTable =
    [
        7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31,
        34, 37, 41, 45, 50, 55, 60, 66, 73, 80, 88, 97, 107, 118, 130, 143,
        157, 173, 190, 209, 230, 253, 279, 307, 337, 371, 408, 449, 494, 544, 598, 658,
        724, 796, 876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066, 2272, 2499, 2749, 3024,
        3327, 3660, 4026, 4428, 4871, 5358, 5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899,
        15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767,
    ];

    private static readonly int[] IndexTable =
    [
        -1, -1, -1, -1, 2, 4, 6, 8,
        -1, -1, -1, -1, 2, 4, 6, 8,
    ];

    public static bool IsValidEncodedChunk(ReadOnlySpan<byte> adpcm)
    {
        if (adpcm.Length < HeaderBytes)
        {
            return false;
        }

        var frames = BinaryPrimitives.ReadUInt16LittleEndian(adpcm[..2]);
        if (frames < MinFrames || frames > MaxFrames)
        {
            return false;
        }

        if (adpcm.Length != HeaderBytes + 2 * (frames / 2))
        {
            return false;
        }

        for (var channel = 0; channel < AudioRules.Channels; channel++)
        {
            var header = 4 + channel * 4;
            var stepIndex = adpcm[header + 2];
            if (stepIndex >= StepTable.Length)
            {
                return false;
            }
        }

        return true;
    }

    public static byte[] EncodeChunk(ReadOnlySpan<byte> pcm)
    {
        if (!AudioRules.IsValidChunk(pcm))
        {
            throw new ArgumentException("Audio chunk is empty, oversized, or not aligned to 16-bit stereo frames.", nameof(pcm));
        }

        var frames = pcm.Length / AudioRules.FrameBytes;
        var nibbleBytes = frames / 2;
        var output = new byte[HeaderBytes + 2 * nibbleBytes];
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(0, 2), (ushort)frames);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(2, 2), 0);

        for (var channel = 0; channel < AudioRules.Channels; channel++)
        {
            var header = 4 + channel * 4;
            var outNibbles = HeaderBytes + channel * nibbleBytes;
            var predictor = (int)BinaryPrimitives.ReadInt16LittleEndian(pcm[(channel * 2)..]);
            var stepIndex = 0;
            BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(header, 2), (short)predictor);
            output[header + 2] = (byte)stepIndex;
            output[header + 3] = 0;

            for (var frame = 1; frame < frames; frame++)
            {
                var sampleOffset = frame * AudioRules.FrameBytes + channel * 2;
                var sample = BinaryPrimitives.ReadInt16LittleEndian(pcm[sampleOffset..]);
                var code = EncodeSample(sample, ref predictor, ref stepIndex);
                WriteNibble(output, outNibbles, frame - 1, code);
            }
        }

        return output;
    }

    public static byte[]? DecodeChunk(ReadOnlySpan<byte> adpcm)
    {
        if (!IsValidEncodedChunk(adpcm))
        {
            return null;
        }

        var frames = (int)BinaryPrimitives.ReadUInt16LittleEndian(adpcm[..2]);
        var nibbleBytes = frames / 2;
        var pcm = new byte[frames * AudioRules.FrameBytes];
        for (var channel = 0; channel < AudioRules.Channels; channel++)
        {
            var header = 4 + channel * 4;
            var inNibbles = HeaderBytes + channel * nibbleBytes;
            var predictor = (int)BinaryPrimitives.ReadInt16LittleEndian(adpcm[header..]);
            var stepIndex = (int)adpcm[header + 2];
            WritePcmSample(pcm, 0, channel, predictor);

            for (var frame = 1; frame < frames; frame++)
            {
                var code = ReadNibble(adpcm, inNibbles, frame - 1);
                predictor = DecodeSample(code, ref predictor, ref stepIndex);
                WritePcmSample(pcm, frame, channel, predictor);
            }
        }

        return pcm;
    }

    private static int EncodeSample(int sample, ref int predictor, ref int stepIndex)
    {
        var step = StepTable[stepIndex];
        var diff = sample - predictor;
        var code = 0;
        if (diff < 0)
        {
            code = 8;
            diff = -diff;
        }

        var delta = step >> 3;
        if (diff >= step)
        {
            code |= 4;
            diff -= step;
            delta += step;
        }

        step >>= 1;
        if (diff >= step)
        {
            code |= 2;
            diff -= step;
            delta += step;
        }

        step >>= 1;
        if (diff >= step)
        {
            code |= 1;
            delta += step;
        }

        if ((code & 8) != 0)
        {
            delta = -delta;
        }

        predictor = Math.Clamp(predictor + delta, short.MinValue, short.MaxValue);
        stepIndex = Math.Clamp(stepIndex + IndexTable[code], 0, StepTable.Length - 1);
        return code;
    }

    private static int DecodeSample(int code, ref int predictor, ref int stepIndex)
    {
        var step = StepTable[stepIndex];
        var delta = step >> 3;
        if ((code & 4) != 0)
        {
            delta += step;
        }

        if ((code & 2) != 0)
        {
            delta += step >> 1;
        }

        if ((code & 1) != 0)
        {
            delta += step >> 2;
        }

        if ((code & 8) != 0)
        {
            delta = -delta;
        }

        predictor = Math.Clamp(predictor + delta, short.MinValue, short.MaxValue);
        stepIndex = Math.Clamp(stepIndex + IndexTable[code & 0x0F], 0, StepTable.Length - 1);
        return predictor;
    }

    private static void WriteNibble(byte[] output, int start, int sampleIndex, int code)
    {
        var offset = start + (sampleIndex >> 1);
        if ((sampleIndex & 1) == 0)
        {
            output[offset] = (byte)(output[offset] & 0xF0 | (code & 0x0F));
        }
        else
        {
            output[offset] = (byte)(output[offset] & 0x0F | ((code & 0x0F) << 4));
        }
    }

    private static int ReadNibble(ReadOnlySpan<byte> input, int start, int sampleIndex)
    {
        var value = input[start + (sampleIndex >> 1)];
        return (sampleIndex & 1) == 0 ? value & 0x0F : (value >> 4) & 0x0F;
    }

    private static void WritePcmSample(byte[] pcm, int frame, int channel, int sample)
    {
        var offset = frame * AudioRules.FrameBytes + channel * 2;
        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(offset, 2), (short)sample);
    }
}
