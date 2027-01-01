using System.Text;

namespace DrishtiRemote.Platform.Linux;

public readonly record struct PpmImage(int Width, int Height, byte[] Bgra);

/// <summary>Parses binary PPM (P6) output from Wayland screenshot tools into BGRA pixels.</summary>
public static class PpmParser
{
    public static bool TryParse(ReadOnlySpan<byte> data, out PpmImage image)
    {
        image = default;
        var index = 0;
        if (!TryReadToken(data, ref index, out var magic) ||
            !string.Equals(magic, "P6", StringComparison.Ordinal) ||
            !TryReadInt(data, ref index, out var width) ||
            !TryReadInt(data, ref index, out var height) ||
            !TryReadInt(data, ref index, out var maxValue))
        {
            return false;
        }

        if (width <= 0 || height <= 0 || maxValue is <= 0 or > 255)
        {
            return false;
        }

        if (index >= data.Length)
        {
            return false;
        }

        // PPM specifies a single whitespace character after maxval. Be tolerant of CRLF.
        if (data[index] == (byte)'\r')
        {
            index++;
            if (index < data.Length && data[index] == (byte)'\n')
            {
                index++;
            }
        }
        else if (IsWhitespace(data[index]))
        {
            index++;
        }
        else
        {
            return false;
        }

        var pixelCount = (long)width * height;
        var required = pixelCount * 3;
        if (required > int.MaxValue - 16 || required > data.Length - index)
        {
            return false;
        }

        var bgra = new byte[pixelCount * 4];
        var src = index;
        var dst = 0;
        for (long i = 0; i < pixelCount; i++)
        {
            var r = data[src++];
            var g = data[src++];
            var b = data[src++];
            if (maxValue != 255)
            {
                r = Scale(r, maxValue);
                g = Scale(g, maxValue);
                b = Scale(b, maxValue);
            }

            bgra[dst++] = b;
            bgra[dst++] = g;
            bgra[dst++] = r;
            bgra[dst++] = 255;
        }

        image = new PpmImage(width, height, bgra);
        return true;
    }

    private static byte Scale(byte value, int maxValue) =>
        (byte)Math.Clamp((value * 255 + maxValue / 2) / maxValue, 0, 255);

    private static bool TryReadInt(ReadOnlySpan<byte> data, ref int index, out int value)
    {
        value = 0;
        if (!TryReadToken(data, ref index, out var token) ||
            !int.TryParse(token, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out value))
        {
            return false;
        }

        return value >= 0;
    }

    private static bool TryReadToken(ReadOnlySpan<byte> data, ref int index, out string token)
    {
        token = string.Empty;
        while (index < data.Length)
        {
            var b = data[index];
            if (IsWhitespace(b))
            {
                index++;
                continue;
            }

            if (b == (byte)'#')
            {
                while (index < data.Length && data[index] != (byte)'\n' && data[index] != (byte)'\r')
                {
                    index++;
                }

                continue;
            }

            break;
        }

        var start = index;
        while (index < data.Length && !IsWhitespace(data[index]) && data[index] != (byte)'#')
        {
            index++;
        }

        if (index == start)
        {
            return false;
        }

        token = Encoding.ASCII.GetString(data[start..index]);
        return true;
    }

    private static bool IsWhitespace(byte value) =>
        value is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r' or 0x0B or 0x0C;
}
