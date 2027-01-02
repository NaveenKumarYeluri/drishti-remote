using System.Text;
using DrishtiRemote.App.ViewModels;
using DrishtiRemote.Core.Net;
using DrishtiRemote.Core.Storage;

namespace DrishtiRemote.Tests.Net;

public sealed class PairingAndQrTests
{
    private readonly record struct VersionSpec(
        int Version,
        int EcPerBlock,
        int Group1Blocks,
        int Group1Data,
        int Group2Blocks,
        int Group2Data,
        int[] AlignmentCenters);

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

    [Fact]
    public void PairingLink_BuildAndParse_RoundTripsWithAndWithoutCode()
    {
        var info = new PairingInfo
        {
            DeviceId = "123456789",
            Name = "Office PC",
            RelayUrl = "wss://relay.example.com/",
            DirectAddress = "192.168.1.20:47821",
            Code = "abcd-2345",
        };

        var withoutCode = PairingLink.Build(info, includeCode: false);
        Assert.DoesNotContain("code=", withoutCode, StringComparison.OrdinalIgnoreCase);
        Assert.True(PairingLink.TryParse(withoutCode, out var parsedNoCode));
        Assert.NotNull(parsedNoCode);
        Assert.Equal("123456789", parsedNoCode.DeviceId);
        Assert.Equal("Office PC", parsedNoCode.Name);
        Assert.Equal("wss://relay.example.com", parsedNoCode.RelayUrl);
        Assert.Equal("192.168.1.20:47821", parsedNoCode.DirectAddress);
        Assert.Null(parsedNoCode.Code);

        var withCode = PairingLink.Build(info, includeCode: true);
        Assert.Contains("code=ABCD2345", withCode, StringComparison.Ordinal);
        Assert.True(PairingLink.TryParse(withCode, out var parsedWithCode));
        Assert.NotNull(parsedWithCode);
        Assert.Equal("ABCD2345", parsedWithCode.Code);
    }

    [Fact]
    public void PairingLink_DirectOnlyIpv6_RoundTrips()
    {
        var info = new PairingInfo
        {
            DirectAddress = "[fe80::1]:47821",
            Name = "Home",
        };

        var link = PairingLink.Build(info);
        Assert.True(PairingLink.TryParse(link, out var parsed));
        Assert.NotNull(parsed);
        Assert.Null(parsed.DeviceId);
        Assert.Equal("[fe80::1]:47821", parsed.DirectAddress);
        Assert.Equal("Home", parsed.Name);
    }

    [Fact]
    public void PairingLink_SanitizesControlAndBidiCharsAndLength()
    {
        var dirty = "PC\u202E\u0007\u2066-" + new string('X', 100);
        var link = PairingLink.Build(new PairingInfo { DeviceId = "123456789", Name = dirty });
        Assert.True(PairingLink.TryParse(link, out var parsed));
        Assert.NotNull(parsed?.Name);
        Assert.DoesNotContain('\u202E', parsed!.Name!);
        Assert.DoesNotContain('\u0007', parsed.Name!);
        Assert.DoesNotContain('\u2066', parsed.Name!);
        Assert.True(parsed.Name!.Length <= 64);
    }

    [Theory]
    [InlineData("")]
    [InlineData("http://example.com")]
    [InlineData("drishti-pair://v2?id=123456789")]
    [InlineData("drishti-pair://v1?name=OnlyName")]
    [InlineData("drishti-pair://v1?id=12345")]
    [InlineData("drishti-pair://v1?id=123456789&password=secret")]
    [InlineData("drishti-pair://v1?id=123456789&pass=secret")]
    [InlineData("drishti-pair://v1?id=123456789&secret=secret")]
    [InlineData("drishti-pair://v1?id=123456789&relay=ftp://relay.example.com")]
    [InlineData("drishti-pair://v1?id=123456789&code=BAD")]
    [InlineData("drishti-pair://v1?direct=not%20valid")]
    public void PairingLink_RejectsInvalidUris(string uri)
    {
        Assert.False(PairingLink.TryParse(uri, out _));
    }

    [Fact]
    public void PairingLink_RejectsOversizedUri()
    {
        var oversized = "drishti-pair://v1?id=123456789&name=" + new string('a', PairingLink.MaxUriLength);
        Assert.False(PairingLink.TryParse(oversized, out _));
    }

    [Fact]
    public void QrCodeEncoder_Versions1Through10_PassStructureFormatReedSolomonAndDecode()
    {
        // One payload per version (versions 1..10, ECC M max byte lengths).
        int[] lengths = [14, 26, 42, 62, 84, 106, 122, 152, 180, 213];
        for (var i = 0; i < lengths.Length; i++)
        {
            var expectedVersion = i + 1;
            var payload = BuildDeterministicPayload(lengths[i]);
            var matrix = QrCodeEncoder.Encode(payload);

            Assert.Equal(expectedVersion, matrix.Version);
            Assert.Equal(expectedVersion * 4 + 17, matrix.Size);
            VerifyStructuralPatterns(matrix, Specs[i]);
            var decoded = DecodeAndVerifyReedSolomon(matrix, Specs[i]);
            Assert.Equal(payload, decoded);
        }
    }

    [Fact]
    public void QrCodeEncoder_TypicalPairingLink_RoundTrips()
    {
        var link = PairingLink.Build(new PairingInfo
        {
            DeviceId = "482910375",
            Name = "Workstation",
            RelayUrl = "wss://relay.example.com",
            DirectAddress = "192.168.1.20:47821",
            Code = "ABCD-2345",
        }, includeCode: true);

        var matrix = QrCodeEncoder.Encode(link);
        var decoded = DecodeAndVerifyReedSolomon(matrix, Specs[matrix.Version - 1]);
        Assert.Equal(link, Encoding.UTF8.GetString(decoded));
    }

    [Fact]
    public void QrCodeEncoder_RejectsPayloadAboveMaxCapacity()
    {
        Assert.Throws<ArgumentException>(() => QrCodeEncoder.Encode(new byte[214]));
    }

    [Fact]
    public void ConnectViewModel_ApplyPairingLink_PopulatesFieldsAndUsesRelayOverrideWithoutMutatingSettings()
    {
        var settings = new AppSettings { RelayUrl = "wss://default.example.com" };
        var vm = new ConnectViewModel(() => settings, () => { }, (_, _, _) => { });

        var relayLink = PairingLink.Build(new PairingInfo
        {
            DeviceId = "987654321",
            Name = "Remote Desk",
            RelayUrl = "wss://custom.example.com",
            Code = "ABCD-2345",
        }, includeCode: true);

        Assert.True(vm.ApplyPairingLink(relayLink));
        Assert.True(vm.IsRelayMode);
        Assert.Equal("987654321", vm.Target);
        Assert.True(vm.UseCode);
        Assert.Equal("ABCD-2345", vm.Secret);
        Assert.Equal("wss://default.example.com", settings.RelayUrl);
        Assert.Contains("wss://custom.example.com", vm.RelayRouteHint, StringComparison.Ordinal);
        Assert.False(vm.HasError);

        // Changing target clears the pairing-link relay override.
        vm.Target = "111222333";
        Assert.Equal(string.Empty, vm.RelayRouteHint);

        // Direct-only link switches to direct mode and clears secret.
        var directLink = PairingLink.Build(new PairingInfo
        {
            DirectAddress = "192.168.1.50:47821",
            Name = "LAN Box",
        });
        Assert.True(vm.ApplyPairingLink(directLink));
        Assert.True(vm.IsDirectMode);
        Assert.Equal("192.168.1.50:47821", vm.Target);
        Assert.Equal(string.Empty, vm.Secret);

        // Invalid link sets error.
        Assert.False(vm.ApplyPairingLink("drishti-pair://v1?id=123456789&password=oops"));
        Assert.True(vm.HasError);
    }

    private static byte[] BuildDeterministicPayload(int length)
    {
        var data = new byte[length];
        for (var i = 0; i < length; i++)
        {
            data[i] = (byte)('!' + (i * 7 + 13) % 90);
        }

        return data;
    }

    private static void VerifyStructuralPatterns(QrCodeMatrix m, VersionSpec spec)
    {
        var size = m.Size;

        // Finder patterns + separators.
        void CheckFinder(int ox, int oy)
        {
            for (var dy = -1; dy <= 7; dy++)
            {
                for (var dx = -1; dx <= 7; dx++)
                {
                    var x = ox + dx;
                    var y = oy + dy;
                    if (x < 0 || x >= size || y < 0 || y >= size) continue;
                    var expected = dx is >= 0 and <= 6 && dy is >= 0 and <= 6 &&
                                   (dx is 0 or 6 || dy is 0 or 6 || (dx is >= 2 and <= 4 && dy is >= 2 and <= 4));
                    Assert.Equal(expected, m[x, y]);
                }
            }
        }

        CheckFinder(0, 0);
        CheckFinder(size - 7, 0);
        CheckFinder(0, size - 7);

        // Timing patterns.
        for (var i = 8; i < size - 8; i++)
        {
            Assert.Equal(i % 2 == 0, m[6, i]);
            Assert.Equal(i % 2 == 0, m[i, 6]);
        }

        // Alignment patterns.
        var centers = spec.AlignmentCenters;
        for (var i = 0; i < centers.Length; i++)
        {
            for (var j = 0; j < centers.Length; j++)
            {
                if ((i == 0 && j == 0) || (i == 0 && j == centers.Length - 1) || (i == centers.Length - 1 && j == 0))
                {
                    continue;
                }

                var cx = centers[i];
                var cy = centers[j];
                for (var dy = -2; dy <= 2; dy++)
                {
                    for (var dx = -2; dx <= 2; dx++)
                    {
                        var expected = Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1;
                        Assert.Equal(expected, m[cx + dx, cy + dy]);
                    }
                }
            }
        }

        // Dark module.
        Assert.True(m[8, size - 8]);

        // Format info copies match each other and expected BCH value for ECC level M (00) + mask.
        var expectedFormatData = (0b00 << 3) | m.Mask;
        var rem = expectedFormatData;
        for (var i = 0; i < 10; i++)
        {
            rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        }

        var expectedBits = ((expectedFormatData << 10) | rem) ^ 0x5412;
        var copy1 = 0;
        for (var i = 0; i <= 5; i++) copy1 |= (m[8, i] ? 1 : 0) << i;
        copy1 |= (m[8, 7] ? 1 : 0) << 6;
        copy1 |= (m[8, 8] ? 1 : 0) << 7;
        copy1 |= (m[7, 8] ? 1 : 0) << 8;
        for (var i = 9; i < 15; i++) copy1 |= (m[14 - i, 8] ? 1 : 0) << i;

        var copy2 = 0;
        for (var i = 0; i < 8; i++) copy2 |= (m[size - 1 - i, 8] ? 1 : 0) << i;
        for (var i = 8; i < 15; i++) copy2 |= (m[8, size - 15 + i] ? 1 : 0) << i;

        Assert.Equal(expectedBits, copy1);
        Assert.Equal(expectedBits, copy2);

        // Version info copies for versions 7+.
        if (spec.Version >= 7)
        {
            var vRem = spec.Version;
            for (var i = 0; i < 12; i++)
            {
                vRem = (vRem << 1) ^ ((vRem >> 11) * 0x1F25);
            }

            var expectedVersion = (spec.Version << 12) | vRem;
            for (var i = 0; i < 18; i++)
            {
                var dark = ((expectedVersion >> i) & 1) != 0;
                var a = size - 11 + i % 3;
                var b = i / 3;
                Assert.Equal(dark, m[a, b]);
                Assert.Equal(dark, m[b, a]);
            }
        }
    }

    private static byte[] DecodeAndVerifyReedSolomon(QrCodeMatrix m, VersionSpec spec)
    {
        var size = m.Size;
        var isFunction = BuildFunctionMask(size, spec);
        var totalData = spec.Group1Blocks * spec.Group1Data + spec.Group2Blocks * spec.Group2Data;
        var totalBlocks = spec.Group1Blocks + spec.Group2Blocks;
        var totalCodewords = totalData + totalBlocks * spec.EcPerBlock;
        var rawCodewords = new byte[totalCodewords];

        var bitIndex = 0;
        var totalBits = totalCodewords * 8;
        for (var right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (var vert = 0; vert < size; vert++)
            {
                for (var j = 0; j < 2; j++)
                {
                    var x = right - j;
                    var upward = ((right + 1) & 2) == 0;
                    var y = upward ? size - 1 - vert : vert;
                    if (isFunction[y * size + x] || bitIndex >= totalBits)
                    {
                        continue;
                    }

                    var dark = m[x, y];
                    if (IsMasked(m.Mask, x, y))
                    {
                        dark = !dark;
                    }

                    if (dark)
                    {
                        rawCodewords[bitIndex >> 3] |= (byte)(1 << (7 - (bitIndex & 7)));
                    }

                    bitIndex++;
                }
            }
        }

        // De-interleave data and EC blocks.
        var dataBlocks = new byte[totalBlocks][];
        var ecBlocks = new byte[totalBlocks][];
        var maxDataLen = 0;
        for (var i = 0; i < totalBlocks; i++)
        {
            var len = i < spec.Group1Blocks ? spec.Group1Data : spec.Group2Data;
            dataBlocks[i] = new byte[len];
            ecBlocks[i] = new byte[spec.EcPerBlock];
            if (len > maxDataLen) maxDataLen = len;
        }

        var cursor = 0;
        for (var i = 0; i < maxDataLen; i++)
        {
            for (var b = 0; b < totalBlocks; b++)
            {
                if (i < dataBlocks[b].Length)
                {
                    dataBlocks[b][i] = rawCodewords[cursor++];
                }
            }
        }

        for (var i = 0; i < spec.EcPerBlock; i++)
        {
            for (var b = 0; b < totalBlocks; b++)
            {
                ecBlocks[b][i] = rawCodewords[cursor++];
            }
        }

        // Verify zero Reed-Solomon syndrome for every block at roots alpha^0..alpha^(ecPerBlock-1).
        for (var b = 0; b < totalBlocks; b++)
        {
            var full = new byte[dataBlocks[b].Length + ecBlocks[b].Length];
            Array.Copy(dataBlocks[b], 0, full, 0, dataBlocks[b].Length);
            Array.Copy(ecBlocks[b], 0, full, dataBlocks[b].Length, ecBlocks[b].Length);
            for (var root = 0; root < spec.EcPerBlock; root++)
            {
                Assert.Equal(0, EvaluateGfPoly(full, GfExp(root)));
            }
        }

        // Concatenate data codewords and parse byte mode payload.
        var data = new byte[totalData];
        var offset = 0;
        for (var b = 0; b < totalBlocks; b++)
        {
            Array.Copy(dataBlocks[b], 0, data, offset, dataBlocks[b].Length);
            offset += dataBlocks[b].Length;
        }

        var readBit = 0;
        int ReadBits(int count)
        {
            var val = 0;
            for (var i = 0; i < count; i++)
            {
                val = (val << 1) | ((data[readBit >> 3] >> (7 - (readBit & 7))) & 1);
                readBit++;
            }

            return val;
        }

        Assert.Equal(0b0100, ReadBits(4));
        var lenBits = spec.Version <= 9 ? 8 : 16;
        var payloadLen = ReadBits(lenBits);
        var payload = new byte[payloadLen];
        for (var i = 0; i < payloadLen; i++)
        {
            payload[i] = (byte)ReadBits(8);
        }

        return payload;
    }

    private static bool[] BuildFunctionMask(int size, VersionSpec spec)
    {
        var mask = new bool[size * size];
        void Mark(int x, int y)
        {
            if (x >= 0 && x < size && y >= 0 && y < size) mask[y * size + x] = true;
        }

        for (var i = 0; i < size; i++)
        {
            Mark(6, i);
            Mark(i, 6);
        }

        void MarkFinder(int ox, int oy)
        {
            for (var dy = -1; dy <= 7; dy++)
            {
                for (var dx = -1; dx <= 7; dx++) Mark(ox + dx, oy + dy);
            }
        }

        MarkFinder(0, 0);
        MarkFinder(size - 7, 0);
        MarkFinder(0, size - 7);

        var centers = spec.AlignmentCenters;
        for (var i = 0; i < centers.Length; i++)
        {
            for (var j = 0; j < centers.Length; j++)
            {
                if ((i == 0 && j == 0) || (i == 0 && j == centers.Length - 1) || (i == centers.Length - 1 && j == 0))
                {
                    continue;
                }

                for (var dy = -2; dy <= 2; dy++)
                {
                    for (var dx = -2; dx <= 2; dx++) Mark(centers[i] + dx, centers[j] + dy);
                }
            }
        }

        for (var i = 0; i <= 8; i++)
        {
            Mark(8, i);
            Mark(i, 8);
        }

        for (var i = 0; i < 8; i++) Mark(size - 1 - i, 8);
        for (var i = 0; i < 8; i++) Mark(8, size - 8 + i);

        if (spec.Version >= 7)
        {
            for (var i = 0; i < 18; i++)
            {
                var a = size - 11 + i % 3;
                var b = i / 3;
                Mark(a, b);
                Mark(b, a);
            }
        }

        return mask;
    }

    private static bool IsMasked(int mask, int x, int y) => mask switch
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

    private static byte GfExp(int power)
    {
        var value = 1;
        for (var i = 0; i < power; i++)
        {
            value <<= 1;
            if ((value & 0x100) != 0) value ^= 0x11D;
        }

        return (byte)value;
    }

    private static byte GfMul(byte a, byte b)
    {
        byte result = 0;
        var x = a;
        var y = b;
        for (var i = 0; i < 8; i++)
        {
            if ((y & 1) != 0) result ^= x;
            var high = (x & 0x80) != 0;
            x <<= 1;
            if (high) x ^= 0x1D;
            y >>= 1;
        }

        return result;
    }

    private static byte EvaluateGfPoly(byte[] poly, byte x)
    {
        byte acc = 0;
        foreach (var coeff in poly)
        {
            acc = (byte)(GfMul(acc, x) ^ coeff);
        }

        return acc;
    }
}
