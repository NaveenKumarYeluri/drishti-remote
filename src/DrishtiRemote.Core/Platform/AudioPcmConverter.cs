using System.Buffers.Binary;
using DrishtiRemote.Core.Protocol;

namespace DrishtiRemote.Core.Platform;

/// <summary>Describes a platform audio format before conversion to the wire PCM format.</summary>
public sealed record AudioInputFormat(int SampleRate, int Channels, int BitsPerSample, bool IsFloat);

/// <summary>
/// Stateful streaming converter from float or integer PCM in the platform mix format to the
/// 48 kHz, 16-bit stereo little-endian PCM format used on the wire. Uses linear interpolation
/// for sample-rate conversion and drops any trailing partial input frame.
/// </summary>
public sealed class AudioPcmConverter
{
    private readonly AudioInputFormat _input;
    private readonly int _bytesPerSample;
    private readonly int _frameBytes;
    private readonly double _step;
    private readonly List<byte> _output = new(AudioRules.ChunkBytes * 2);
    private float _previousLeft;
    private float _previousRight;
    private bool _hasPrevious;
    private double _position;

    public AudioPcmConverter(AudioInputFormat input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.SampleRate is < 1 or > 384000)
        {
            throw new ArgumentOutOfRangeException(nameof(input), "Unsupported sample rate.");
        }

        if (input.Channels is < 1 or > 16)
        {
            throw new ArgumentOutOfRangeException(nameof(input), "Unsupported channel count.");
        }

        if (input.IsFloat && input.BitsPerSample != 32)
        {
            throw new ArgumentException("Floating-point input must be 32-bit.", nameof(input));
        }

        if (!input.IsFloat && input.BitsPerSample is not (16 or 24 or 32))
        {
            throw new ArgumentException("Unsupported PCM sample size.", nameof(input));
        }

        _input = input;
        _bytesPerSample = input.BitsPerSample / 8;
        _frameBytes = _bytesPerSample * input.Channels;
        _step = input.SampleRate / (double)AudioRules.SampleRate;
    }

    public byte[] Convert(ReadOnlySpan<byte> input)
    {
        _output.Clear();
        if (_frameBytes <= 0 || input.Length < _frameBytes)
        {
            return [];
        }

        var frames = input.Length / _frameBytes;
        for (var i = 0; i < frames; i++)
        {
            var frame = input.Slice(i * _frameBytes, _frameBytes);
            DecodeFrame(frame, out var left, out var right);
            if (!_hasPrevious)
            {
                _previousLeft = left;
                _previousRight = right;
                _hasPrevious = true;
                _position = 0;
                continue;
            }

            while (_position < 1.0)
            {
                var t = (float)_position;
                var l = _previousLeft + ((left - _previousLeft) * t);
                var r = _previousRight + ((right - _previousRight) * t);
                Emit(l, r);
                _position += _step;
            }

            _position -= 1.0;
            _previousLeft = left;
            _previousRight = right;
        }

        return _output.Count == 0 ? [] : _output.ToArray();
    }

    private void DecodeFrame(ReadOnlySpan<byte> frame, out float left, out float right)
    {
        left = DecodeSample(frame, 0);
        right = _input.Channels > 1 ? DecodeSample(frame, 1) : left;
    }

    private float DecodeSample(ReadOnlySpan<byte> frame, int channel)
    {
        var offset = channel * _bytesPerSample;
        if (_input.IsFloat)
        {
            var bits = BinaryPrimitives.ReadInt32LittleEndian(frame[offset..]);
            var value = BitConverter.Int32BitsToSingle(bits);
            return float.IsFinite(value) ? value : 0f;
        }

        return _input.BitsPerSample switch
        {
            16 => BinaryPrimitives.ReadInt16LittleEndian(frame[offset..]) / 32768f,
            24 => Decode24(frame.Slice(offset, 3)) / 8388608f,
            _ => BinaryPrimitives.ReadInt32LittleEndian(frame[offset..]) / 2147483648f,
        };
    }

    private static int Decode24(ReadOnlySpan<byte> bytes)
    {
        var value = bytes[0] | (bytes[1] << 8) | (bytes[2] << 16);
        if ((value & 0x800000) != 0)
        {
            value |= unchecked((int)0xFF000000);
        }

        return value;
    }

    private void Emit(float left, float right)
    {
        AppendSample(left);
        AppendSample(right);
    }

    private void AppendSample(float value)
    {
        var clamped = float.IsFinite(value) ? Math.Clamp(value, -1f, 1f) : 0f;
        var sample = (short)Math.Round(clamped * 32767f, MidpointRounding.AwayFromZero);
        _output.Add((byte)(sample & 0xFF));
        _output.Add((byte)((sample >> 8) & 0xFF));
    }
}
