using System.Text;
using DrishtiRemote.Core.Protocol;

namespace DrishtiRemote.Tests.Protocol;

public class FileTransferTests
{
    [Fact]
    public void FileChunkPacket_RoundTrips()
    {
        var id = Guid.NewGuid();
        var chunk = new FileChunkPacket
        {
            TransferId = id,
            Offset = 65_536,
            Data = [1, 2, 3, 4, 250],
        };

        var encoded = chunk.Encode();
        Assert.Equal(FileChunkPacket.HeaderSize + chunk.Data.Length, encoded.Length);
        Assert.True(FileChunkPacket.TryDecode(encoded, out var decoded));

        Assert.NotNull(decoded);
        Assert.Equal(id, decoded!.TransferId);
        Assert.Equal(65_536, decoded.Offset);
        Assert.Equal(chunk.Data, decoded.Data);
    }

    [Fact]
    public void FileChunkPacket_InvalidPayloads_AreRejected()
    {
        Assert.False(FileChunkPacket.TryDecode(new byte[FileChunkPacket.HeaderSize - 1], out _));

        var header = new byte[FileChunkPacket.HeaderSize + 1];
        Guid.NewGuid().TryWriteBytes(header.AsSpan(0, 16));
        header[FileChunkPacket.HeaderSize] = 1;
        Assert.True(FileChunkPacket.TryDecode(header, out _));

        // Empty transfer id.
        var emptyId = (byte[])header.Clone();
        Array.Clear(emptyId, 0, 16);
        Assert.False(FileChunkPacket.TryDecode(emptyId, out _));

        // Negative offset.
        var negativeOffset = (byte[])header.Clone();
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(negativeOffset.AsSpan(16), -1);
        Assert.False(FileChunkPacket.TryDecode(negativeOffset, out _));

        // No data.
        Assert.False(FileChunkPacket.TryDecode(header.AsSpan(0, FileChunkPacket.HeaderSize), out _));

        // Oversized chunk.
        var oversized = new byte[FileChunkPacket.HeaderSize + FileTransferRules.ChunkSize + 1];
        Guid.NewGuid().TryWriteBytes(oversized.AsSpan(0, 16));
        Assert.False(FileChunkPacket.TryDecode(oversized, out _));

        Assert.Throws<ArgumentException>(() => new FileChunkPacket { TransferId = Guid.Empty, Data = [1] }.Encode());
        Assert.Throws<ArgumentException>(() => new FileChunkPacket { TransferId = Guid.NewGuid(), Offset = -1, Data = [1] }.Encode());
    }

    [Fact]
    public void SessionPacketCodec_FileChunkRoundTrip()
    {
        var chunk = new FileChunkPacket
        {
            TransferId = Guid.NewGuid(),
            Offset = 0,
            Data = Encoding.UTF8.GetBytes("file bytes"),
        };

        var encoded = SessionPacketCodec.Encode(chunk);
        Assert.Equal((byte)PacketKind.FileChunk, encoded[0]);

        var packet = SessionPacketCodec.Decode(encoded);
        var fileChunk = Assert.IsType<SessionPacket.FileChunk>(packet);
        Assert.Equal(chunk.TransferId, fileChunk.Chunk.TransferId);
        Assert.Equal(chunk.Offset, fileChunk.Chunk.Offset);
        Assert.Equal(chunk.Data, fileChunk.Chunk.Data);
    }

    [Theory]
    [InlineData("report.pdf", "report.pdf")]
    [InlineData("../../evil.txt", "evil.txt")]
    [InlineData("..\\..\\evil.txt", "evil.txt")]
    [InlineData("C:\\Users\\someone\\Desktop\\photo.png", "photo.png")]
    [InlineData("a<b>c?.txt", "a_b_c_.txt")]
    [InlineData("  padded.txt  ", "padded.txt")]
    [InlineData("trailing...", "trailing")]
    [InlineData("CON.txt", "_CON.txt")]
    [InlineData("nul", "_nul")]
    [InlineData("COM1.log", "_COM1.log")]
    [InlineData("COM0.log", "_COM0.log")]
    [InlineData("LPT0", "_LPT0")]
    [InlineData("CONIN$", "_CONIN$")]
    [InlineData("CONOUT$.txt", "_CONOUT$.txt")]
    [InlineData("CLOCK$", "_CLOCK$")]
    [InlineData("LPT9", "_LPT9")]
    public void SanitizeFileName_RemovesPathsAndUnsafeNames(string input, string expected)
    {
        Assert.Equal(expected, FileTransferRules.SanitizeFileName(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("...")]
    [InlineData("folder/")]
    [InlineData("folder/.")]
    public void SanitizeFileName_RejectsEmptyResults(string? input)
    {
        Assert.Equal(string.Empty, FileTransferRules.SanitizeFileName(input));
    }

    [Fact]
    public void SanitizeFileName_TruncatesLongNamesAndKeepsExtension()
    {
        var name = new string('a', 300) + ".pdf";
        var sanitized = FileTransferRules.SanitizeFileName(name);

        Assert.True(sanitized.Length <= FileTransferRules.MaxFileNameLength);
        Assert.EndsWith(".pdf", sanitized, StringComparison.Ordinal);
    }

    [Fact]
    public void FileTransferProgress_ComputesPercentSafely()
    {
        Assert.Equal(50, new FileTransferProgress("a.bin", 50, 100).Percent);
        Assert.Equal(100, new FileTransferProgress("empty.bin", 0, 0).Percent);
        Assert.Equal(100, new FileTransferProgress("a.bin", 200, 100).Percent);
        Assert.Equal(0, new FileTransferProgress("a.bin", -5, 100).Percent);
        Assert.False(new FileTransferProgress("a.bin", 50, 100).Resumed);
        Assert.True(new FileTransferProgress("a.bin", 50, 100) { Resumed = true }.Resumed);
    }

    [Fact]
    public void FileTransferResult_OkCarriesResumedFlag()
    {
        var plain = FileTransferResult.Ok("a.bin");
        Assert.True(plain.Success);
        Assert.False(plain.Resumed);

        var resumed = FileTransferResult.Ok("a.bin", resumed: true);
        Assert.True(resumed.Success);
        Assert.True(resumed.Resumed);
        Assert.Equal("a.bin", resumed.SavedFileName);

        Assert.False(FileTransferResult.Fail("nope").Success);
    }

    [Fact]
    public void ControlMessage_RoundTripsResumeFields()
    {
        var message = new ControlMessage
        {
            Type = ControlTypes.FileAccept,
            TransferId = Guid.NewGuid().ToString("D"),
            ResumeKey = new string('a', 64),
            ResumeOffset = 123_456,
        };

        var decoded = ControlMessageSerializer.Deserialize(ControlMessageSerializer.SerializeToUtf8(message));
        Assert.NotNull(decoded);
        Assert.Equal(message.ResumeKey, decoded!.ResumeKey);
        Assert.Equal(message.ResumeOffset, decoded.ResumeOffset);
    }

    [Theory]
    [InlineData("0123456789abcdef0123456789ABCDEF0123456789abcdef0123456789abcdef", "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("  ABCDEF0123456789abcdef0123456789abcdef0123456789abcdef0123456789  ", "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789")]
    public void TryValidateResumeKey_NormalizesValidHex(string input, string expected)
    {
        Assert.True(FileTransferRules.TryValidateResumeKey(input, out var normalized));
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcde")] // 63 chars
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0")] // 65 chars
    [InlineData("../0123456789abcdef0123456789abcdef0123456789abcdef0123456789ab")]
    [InlineData("gggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggg")]
    public void TryValidateResumeKey_RejectsInvalidValues(string? input)
    {
        Assert.False(FileTransferRules.TryValidateResumeKey(input, out var normalized));
        Assert.Equal(string.Empty, normalized);
    }

    [Fact]
    public async Task ComputeResumeKey_IsDeterministicAndContentSensitive()
    {
        var root = Path.Combine(Path.GetTempPath(), "drishti-resume-key-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            var first = Path.Combine(root, "a.bin");
            var second = Path.Combine(root, "b.bin");
            await File.WriteAllBytesAsync(first, [1, 2, 3, 4]);
            await File.WriteAllBytesAsync(second, [1, 2, 3, 5]);

            var keyA = await FileTransferRules.ComputeResumeKeyAsync(first);
            var keyB = await FileTransferRules.ComputeResumeKeyAsync(first);
            var keyC = await FileTransferRules.ComputeResumeKeyAsync(second);

            Assert.True(FileTransferRules.TryValidateResumeKey(keyA, out _));
            Assert.Equal(keyA, keyB);
            Assert.NotEqual(keyA, keyC);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void ResumablePartial_StagesResumesFinalizesAndAvoidsCollisions()
    {
        var root = Path.Combine(Path.GetTempPath(), "drishti-partial-test-" + Guid.NewGuid().ToString("N"));
        var directory = Path.Combine(root, "received");
        var key = new string('a', 64);
        var payload = Enumerable.Range(0, 200_000).Select(i => (byte)(i % 251)).ToArray();

        try
        {
            var (firstStream, firstOffset) = FileTransferRules.OpenResumablePartial(directory, key, payload.Length);
            Assert.Equal(0, firstOffset);
            firstStream.Write(payload, 0, 70_000);
            firstStream.Dispose();

            Assert.Equal(70_000, FileTransferRules.InspectResumableOffset(directory, key, payload.Length));
            Assert.Equal(0, FileTransferRules.InspectResumableOffset(directory, key, 69_999));

            var (resumeStream, resumeOffset) = FileTransferRules.OpenResumablePartial(directory, key, payload.Length);
            Assert.Equal(70_000, resumeOffset);
            resumeStream.Write(payload, 70_000, payload.Length - 70_000);
            resumeStream.Dispose();

            // Pre-existing destination forces a unique final name.
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "report.bin"), "old");
            var (savedName, finalPath) = FileTransferRules.FinalizeResumablePartial(directory, key, "report.bin");

            Assert.Equal("report (1).bin", savedName);
            Assert.Equal(Path.Combine(directory, "report (1).bin"), finalPath);
            Assert.Equal(payload, File.ReadAllBytes(finalPath));
            Assert.False(File.Exists(FileTransferRules.GetPartialPath(directory, key)));
            Assert.Equal("old", File.ReadAllText(Path.Combine(directory, "report.bin")));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void ResumablePartial_OversizedStalePartialIsDiscardedAndOldPartialsPruned()
    {
        var root = Path.Combine(Path.GetTempPath(), "drishti-partial-test-" + Guid.NewGuid().ToString("N"));
        var directory = Path.Combine(root, "received");
        var key = new string('b', 64);
        var oldKey = new string('c', 64);

        try
        {
            var partialPath = FileTransferRules.GetPartialPath(directory, key);
            var oldPartialPath = FileTransferRules.GetPartialPath(directory, oldKey);
            Directory.CreateDirectory(Path.GetDirectoryName(partialPath)!);
            File.WriteAllBytes(partialPath, new byte[100]);
            File.WriteAllBytes(oldPartialPath, new byte[32]);
            File.SetLastWriteTimeUtc(oldPartialPath, DateTime.UtcNow - TimeSpan.FromDays(30));

            var (stream, offset) = FileTransferRules.OpenResumablePartial(directory, key, expectedSize: 50);
            using (stream)
            {
                Assert.Equal(0, offset);
                Assert.Equal(0, stream.Length);
            }

            Assert.False(File.Exists(oldPartialPath));

            var freshKey = new string('d', 64);
            File.WriteAllBytes(FileTransferRules.GetPartialPath(directory, freshKey), new byte[10]);
            var removed = FileTransferRules.PruneStalePartials(directory, DateTimeOffset.UtcNow);
            Assert.Equal(0, removed);
            Assert.True(File.Exists(FileTransferRules.GetPartialPath(directory, freshKey)));
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch
        {
            // Best effort cleanup.
        }
    }

    [Fact]
    public void CreateUniqueReceiveFile_CreatesFolderAndAvoidsCollisions()
    {
        var parent = Path.Combine(Path.GetTempPath(), "drishti-receive-test-" + Guid.NewGuid().ToString("N"));
        var directory = Path.Combine(parent, "nested");

        try
        {
            var (firstStream, firstName, firstPath) = FileTransferRules.CreateUniqueReceiveFile(directory, "photo.jpg");
            using (firstStream)
            {
                firstStream.WriteByte(1);
            }

            Assert.Equal("photo.jpg", firstName);
            Assert.Equal(Path.Combine(directory, "photo.jpg"), firstPath);

            var (secondStream, secondName, _) = FileTransferRules.CreateUniqueReceiveFile(directory, "photo.jpg");
            using (secondStream)
            {
            }

            Assert.Equal("photo (1).jpg", secondName);

            var (thirdStream, thirdName, _) = FileTransferRules.CreateUniqueReceiveFile(directory, "photo.jpg");
            using (thirdStream)
            {
            }

            Assert.Equal("photo (2).jpg", thirdName);
        }
        finally
        {
            try
            {
                if (Directory.Exists(parent))
                {
                    Directory.Delete(parent, recursive: true);
                }
            }
            catch
            {
                // Best effort cleanup of test temp folders.
            }
        }
    }
}
