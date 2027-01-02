using System.Text;

namespace DrishtiRemote.Core.Net;

/// <summary>Rendered QR code module grid (true = dark module, false = light module).</summary>
public sealed class QrCodeMatrix
{
    private readonly bool[] _modules;

    internal QrCodeMatrix(int version, int size, int mask, bool[] modules)
    {
        Version = version;
        Size = size;
        Mask = mask;
        _modules = modules;
    }

    public int Version { get; }
    public int Size { get; }
    public int Mask { get; }

    public bool this[int x, int y] => _modules[y * Size + x];
}

/// <summary>
/// Dependency-free ISO/IEC 18004 QR Code encoder (byte mode, error correction level M,
/// versions 1–10, up to 213 UTF-8 bytes) used to render pairing QR codes on desktop and mobile.
/// </summary>
public static class QrCodeEncoder
{
    private readonly record struct VersionSpec(
        int Version,
        int EcPerBlock,
        int Group1Blocks,
        int Group1Data,
        int Group2Blocks,
        int Group2Data,
        int[] AlignmentCenters)
    {
        public int TotalDataCodewords => Group1Blocks * Group1Data + Group2Blocks * Group2Data;
        public int Size => Version * 4 + 17;
        public int LengthBits => Version <= 9 ? 8 : 16;
        public int MaxByteLength => (TotalDataCodewords * 8 - 4 - LengthBits) / 8;
    }

    // ISO/IEC 18004 Table 9 & Annex E — Error Correction Level M (15% recovery), versions 1–10.
    private static readonly VersionSpec[] Specs =
    [
        new(1,  10, 1, 16, 0, 0,  []),
        new(2,  16, 1, 28, 0, 0,  [6, 18]),
        new(3,  26, 1, 44, 0, 0,  [6, 22]),
        new(4,  18, 2, 32, 0, 0,  [6, 26]),
        new(5,  24, 2, 43, 0, 0,  [6, 30]),
        new(6,  16, 4, 27, 0, 0,  [6, 34]),
        new(7,  18, 4, 31, 0, 0,  [6, 22, 38]),
        new(8,  22, 2, 38, 2, 39, [6, 24, 42]),
        new(9,  22, 3, 36, 2, 37, [6, 26, 46]),
        new(10, 26, 4, 43, 1, 44, [6, 28, 50]),
    ];

    private static readonly byte[] GfExp = new byte[512];
    private static readonly byte[] GfLog = new byte[256];

    static QrCodeEncoder()
    {
        var value = 1;
        for (var i = 0; i < 255; i++)
        {
            GfExp[i] = (byte)value;
            GfLog[value] = (byte)i;
            value <<= 1;
            if ((value & 0x100) != 0)
            {
                value ^= 0x11D;
            }
        }

        for (var i = 255; i < 512; i++)
        {
            GfExp[i] = GfExp[i - 255];
        }
    }

    public static QrCodeMatrix Encode(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var bytes = Encoding.UTF8.GetBytes(text);
        return Encode(bytes);
    }

    public static QrCodeMatrix Encode(ReadOnlySpan<byte> payload)
    {
        VersionSpec? selected = null;
        foreach (var spec in Specs)
        {
            if (payload.Length <= spec.MaxByteLength)
            {
                selected = spec;
                break;
            }
        }

        if (selected is null)
        {
            throw new ArgumentException($"QR payload of {payload.Length} bytes exceeds the maximum supported size (213 bytes).");
        }

        var version = selected.Value;
        var dataCodewords = BuildDataCodewords(payload, version);
        var interleaved = InterleaveWithEcc(dataCodewords, version);

        var size = version.Size;
        var baseModules = new bool[size * size];
        var isFunction = new bool[size * size];
        DrawFunctionPatterns(version, baseModules, isFunction);
        DrawCodewords(interleaved, size, baseModules, isFunction);

        var bestMask = 0;
        var bestPenalty = int.MaxValue;
        bool[]? bestModules = null;

        for (var mask = 0; mask < 8; mask++)
        {
            var candidate = (bool[])baseModules.Clone();
            ApplyMask(mask, size, candidate, isFunction);
            DrawFormatBits(mask, size, candidate);
            var penalty = ComputePenalty(size, candidate);
            if (penalty < bestPenalty)
            {
                bestPenalty = penalty;
                bestMask = mask;
                bestModules = candidate;
            }
        }

        return new QrCodeMatrix(version.Version, size, bestMask, bestModules!);
    }

    private static byte[] BuildDataCodewords(ReadOnlySpan<byte> payload, VersionSpec spec)
    {
        var bitCount = spec.TotalDataCodewords * 8;
        var bits = new bool[bitCount];
        var pos = 0;

        void AppendBits(int value, int length)
        {
            for (var i = length - 1; i >= 0; i--)
            {
                bits[pos++] = ((value >> i) & 1) != 0;
            }
        }

        // Byte mode indicator = 0100.
        AppendBits(0b0100, 4);
        AppendBits(payload.Length, spec.LengthBits);
        foreach (var b in payload)
        {
            AppendBits(b, 8);
        }

        // Up to 4 terminator zero bits.
        var terminator = Math.Min(4, bitCount - pos);
        pos += terminator;

        // Pad to byte boundary.
        while (pos % 8 != 0)
        {
            pos++;
        }

        var codewords = new byte[spec.TotalDataCodewords];
        var byteIndex = 0;
        for (var i = 0; i < pos; i += 8)
        {
            byte value = 0;
            for (var j = 0; j < 8; j++)
            {
                value = (byte)((value << 1) | (bits[i + j] ? 1 : 0));
            }

            codewords[byteIndex++] = value;
        }

        // Alternating pad codewords 0xEC, 0x11.
        var padToggle = false;
        while (byteIndex < codewords.Length)
        {
            codewords[byteIndex++] = padToggle ? (byte)0x11 : (byte)0xEC;
            padToggle = !padToggle;
        }

        return codewords;
    }

    private static byte[] InterleaveWithEcc(byte[] dataCodewords, VersionSpec spec)
    {
        var totalBlocks = spec.Group1Blocks + spec.Group2Blocks;
        var dataBlocks = new byte[totalBlocks][];
        var ecBlocks = new byte[totalBlocks][];
        var generator = BuildReedSolomonGenerator(spec.EcPerBlock);

        var offset = 0;
        var maxDataLen = 0;
        for (var i = 0; i < totalBlocks; i++)
        {
            var dataLen = i < spec.Group1Blocks ? spec.Group1Data : spec.Group2Data;
            var block = new byte[dataLen];
            Array.Copy(dataCodewords, offset, block, 0, dataLen);
            offset += dataLen;
            dataBlocks[i] = block;
            ecBlocks[i] = ComputeReedSolomonRemainder(block, generator);
            if (dataLen > maxDataLen)
            {
                maxDataLen = dataLen;
            }
        }

        var output = new byte[dataCodewords.Length + totalBlocks * spec.EcPerBlock];
        var outIndex = 0;
        for (var i = 0; i < maxDataLen; i++)
        {
            for (var b = 0; b < totalBlocks; b++)
            {
                if (i < dataBlocks[b].Length)
                {
                    output[outIndex++] = dataBlocks[b][i];
                }
            }
        }

        for (var i = 0; i < spec.EcPerBlock; i++)
        {
            for (var b = 0; b < totalBlocks; b++)
            {
                output[outIndex++] = ecBlocks[b][i];
            }
        }

        return output;
    }

    private static byte[] BuildReedSolomonGenerator(int degree)
    {
        var poly = new byte[degree];
        poly[degree - 1] = 1;
        var root = 1;
        for (var i = 0; i < degree; i++)
        {
            for (var j = 0; j < degree; j++)
            {
                poly[j] = GfMultiply(poly[j], (byte)root);
                if (j + 1 < degree)
                {
                    poly[j] ^= poly[j + 1];
                }
            }

            root = GfMultiply((byte)root, 2);
        }

        return poly;
    }

    private static byte[] ComputeReedSolomonRemainder(byte[] data, byte[] generator)
    {
        var result = new byte[generator.Length];
        foreach (var b in data)
        {
            var factor = (byte)(b ^ result[0]);
            Array.Copy(result, 1, result, 0, result.Length - 1);
            result[^1] = 0;
            for (var i = 0; i < generator.Length; i++)
            {
                result[i] ^= GfMultiply(generator[i], factor);
            }
        }

        return result;
    }

    private static byte GfMultiply(byte x, byte y) =>
        x == 0 || y == 0 ? (byte)0 : GfExp[GfLog[x] + GfLog[y]];

    private static void DrawFunctionPatterns(VersionSpec spec, bool[] modules, bool[] isFunction)
    {
        var size = spec.Size;

        void SetFunc(int x, int y, bool dark)
        {
            var idx = y * size + x;
            modules[idx] = dark;
            isFunction[idx] = true;
        }

        // Timing patterns.
        for (var i = 0; i < size; i++)
        {
            SetFunc(6, i, i % 2 == 0);
            SetFunc(i, 6, i % 2 == 0);
        }

        // Finder patterns + separators.
        void DrawFinder(int originX, int originY)
        {
            for (var dy = -1; dy <= 7; dy++)
            {
                for (var dx = -1; dx <= 7; dx++)
                {
                    var x = originX + dx;
                    var y = originY + dy;
                    if (x < 0 || x >= size || y < 0 || y >= size)
                    {
                        continue;
                    }

                    var dark = dx is >= 0 and <= 6 && dy is >= 0 and <= 6 &&
                               (dx is 0 or 6 || dy is 0 or 6 || (dx is >= 2 and <= 4 && dy is >= 2 and <= 4));
                    SetFunc(x, y, dark);
                }
            }
        }

        DrawFinder(0, 0);
        DrawFinder(size - 7, 0);
        DrawFinder(0, size - 7);

        // Alignment patterns.
        var centers = spec.AlignmentCenters;
        var count = centers.Length;
        for (var i = 0; i < count; i++)
        {
            for (var j = 0; j < count; j++)
            {
                if ((i == 0 && j == 0) || (i == 0 && j == count - 1) || (i == count - 1 && j == 0))
                {
                    continue;
                }

                var cx = centers[i];
                var cy = centers[j];
                for (var dy = -2; dy <= 2; dy++)
                {
                    for (var dx = -2; dx <= 2; dx++)
                    {
                        var dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                        SetFunc(cx + dx, cy + dy, dist != 1);
                    }
                }
            }
        }

        // Reserve format information areas (filled per mask later).
        for (var i = 0; i <= 5; i++) SetFunc(8, i, false);
        SetFunc(8, 7, false);
        SetFunc(8, 8, false);
        SetFunc(7, 8, false);
        for (var i = 9; i < 15; i++) SetFunc(14 - i, 8, false);
        for (var i = 0; i < 8; i++) SetFunc(size - 1 - i, 8, false);
        for (var i = 8; i < 15; i++) SetFunc(8, size - 15 + i, false);
        SetFunc(8, size - 8, true); // Dark module.

        // Version information for versions 7+.
        if (spec.Version >= 7)
        {
            var rem = spec.Version;
            for (var i = 0; i < 12; i++)
            {
                rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
            }

            var bits = (spec.Version << 12) | rem;
            for (var i = 0; i < 18; i++)
            {
                var dark = ((bits >> i) & 1) != 0;
                var a = size - 11 + i % 3;
                var b = i / 3;
                SetFunc(a, b, dark);
                SetFunc(b, a, dark);
            }
        }
    }

    private static void DrawCodewords(byte[] data, int size, bool[] modules, bool[] isFunction)
    {
        var bitIndex = 0;
        var totalBits = data.Length * 8;
        for (var right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6)
            {
                right = 5;
            }

            for (var vert = 0; vert < size; vert++)
            {
                for (var j = 0; j < 2; j++)
                {
                    var x = right - j;
                    var upward = ((right + 1) & 2) == 0;
                    var y = upward ? size - 1 - vert : vert;
                    var idx = y * size + x;
                    if (!isFunction[idx] && bitIndex < totalBits)
                    {
                        modules[idx] = ((data[bitIndex >> 3] >> (7 - (bitIndex & 7))) & 1) != 0;
                        bitIndex++;
                    }
                }
            }
        }
    }

    private static void ApplyMask(int mask, int size, bool[] modules, bool[] isFunction)
    {
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var idx = y * size + x;
                if (isFunction[idx])
                {
                    continue;
                }

                var invert = mask switch
                {
                    0 => (x + y) % 2 == 0,
                    1 => y % 2 == 0,
                    2 => x % 3 == 0,
                    3 => (x + y) % 3 == 0,
                    4 => (x / 3 + y / 2) % 2 == 0,
                    5 => x * y % 2 + x * y % 3 == 0,
                    6 => (x * y % 2 + x * y % 3) % 2 == 0,
                    7 => ((x + y) % 2 + x * y % 3) % 2 == 0,
                    _ => false,
                };
                if (invert)
                {
                    modules[idx] = !modules[idx];
                }
            }
        }
    }

    private static void DrawFormatBits(int mask, int size, bool[] modules)
    {
        // ECC Level M format indicator bits = 00.
        var data = (0b00 << 3) | mask;
        var rem = data;
        for (var i = 0; i < 10; i++)
        {
            rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        }

        var bits = ((data << 10) | rem) ^ 0x5412;

        // First copy (around top-left finder).
        for (var i = 0; i <= 5; i++) modules[i * size + 8] = GetBit(bits, i);
        modules[7 * size + 8] = GetBit(bits, 6);
        modules[8 * size + 8] = GetBit(bits, 7);
        modules[8 * size + 7] = GetBit(bits, 8);
        for (var i = 9; i < 15; i++) modules[8 * size + (14 - i)] = GetBit(bits, i);

        // Second copy (top-right and bottom-left).
        for (var i = 0; i < 8; i++) modules[8 * size + (size - 1 - i)] = GetBit(bits, i);
        for (var i = 8; i < 15; i++) modules[(size - 15 + i) * size + 8] = GetBit(bits, i);
        modules[(size - 8) * size + 8] = true;
    }

    private static bool GetBit(int value, int bitIndex) => ((value >> bitIndex) & 1) != 0;

    private static int ComputePenalty(int size, bool[] modules)
    {
        var penalty = 0;

        // Rule 1 & 3: runs and finder-like patterns in rows.
        for (var y = 0; y < size; y++)
        {
            var runColor = modules[y * size];
            var runLen = 1;
            var history = new int[7];
            for (var x = 0; x < size; x++)
            {
                var dark = modules[y * size + x];
                if (x > 0)
                {
                    if (dark == runColor)
                    {
                        runLen++;
                        if (runLen == 5) penalty += 3;
                        else if (runLen > 5) penalty++;
                    }
                    else
                    {
                        PushRun(history, runLen);
                        if (!runColor) penalty += CheckFinderRatio(history);
                        runColor = dark;
                        runLen = 1;
                    }
                }
            }

            PushRun(history, runLen);
            if (!runColor) penalty += CheckFinderRatio(history);
        }

        // Rule 1 & 3: columns.
        for (var x = 0; x < size; x++)
        {
            var runColor = modules[x];
            var runLen = 1;
            var history = new int[7];
            for (var y = 0; y < size; y++)
            {
                var dark = modules[y * size + x];
                if (y > 0)
                {
                    if (dark == runColor)
                    {
                        runLen++;
                        if (runLen == 5) penalty += 3;
                        else if (runLen > 5) penalty++;
                    }
                    else
                    {
                        PushRun(history, runLen);
                        if (!runColor) penalty += CheckFinderRatio(history);
                        runColor = dark;
                        runLen = 1;
                    }
                }
            }

            PushRun(history, runLen);
            if (!runColor) penalty += CheckFinderRatio(history);
        }

        // Rule 2: 2x2 solid blocks.
        for (var y = 0; y < size - 1; y++)
        {
            for (var x = 0; x < size - 1; x++)
            {
                var c = modules[y * size + x];
                if (c == modules[y * size + x + 1] &&
                    c == modules[(y + 1) * size + x] &&
                    c == modules[(y + 1) * size + x + 1])
                {
                    penalty += 3;
                }
            }
        }

        // Rule 4: balance of dark modules.
        var darkCount = 0;
        for (var i = 0; i < modules.Length; i++)
        {
            if (modules[i]) darkCount++;
        }

        var total = modules.Length;
        var k = Math.Abs(darkCount * 20 - total * 10) / total;
        penalty += k * 10;
        return penalty;
    }

    private static void PushRun(int[] history, int runLength)
    {
        for (var i = history.Length - 1; i >= 1; i--)
        {
            history[i] = history[i - 1];
        }

        history[0] = runLength;
    }

    private static int CheckFinderRatio(int[] h)
    {
        var n = h[1];
        if (n <= 0 || h[2] != n || h[3] != n * 3 || h[4] != n || h[5] != n)
        {
            return 0;
        }

        var count = 0;
        if (h[0] >= 4 * n && h[6] >= n) count++;
        if (h[6] >= 4 * n && h[0] >= n) count++;
        return count * 40;
    }
}
