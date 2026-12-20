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
