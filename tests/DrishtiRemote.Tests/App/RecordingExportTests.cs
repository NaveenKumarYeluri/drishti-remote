using System.Buffers.Binary;
using System.Text;
using DrishtiRemote.App.Services;
using DrishtiRemote.App.ViewModels;
using DrishtiRemote.Core.Protocol;
using SkiaSharp;
using static DrishtiRemote.Tests.App.ViewModelTestHarness;

namespace DrishtiRemote.Tests.App;

public class RecordingExportTests
{
    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private static string CreateRecording(string directory, int frameCount = 3)
    {
        long elapsed = 0;
        var recorder = SessionRecorder.Start(
            "Export PC",
            directory,
            "0.1.0-test",
            new DateTimeOffset(2026, 12, 26, 10, 0, 0, TimeSpan.Zero),
            () => elapsed);
        var payloads = new List<byte[]>
        {
            new byte[] { 0xFF, 0xD8, 1, 2, 0xFF, 0xD9 },
            new byte[] { 0xFF, 0xD8, 3, 4, 5, 0xFF, 0xD9 },
            new byte[] { 0xFF, 0xD8, 6, 0xFF, 0xD9 },
            new byte[] { 0xFF, 0xD8, 7, 8, 9, 10, 11, 0xFF, 0xD9 },
            new byte[] { 0xFF, 0xD8, 12, 0xFF, 0xD9 },
        };
        for (var i = 0; i < frameCount; i++)
        {
            elapsed = i * 200;
            var payload = payloads[i % payloads.Count];
            Assert.Equal(
                SessionRecordingWriteStatus.Written,
                recorder.WriteFrame(new VideoFramePacket { Width = 320, Height = 180, Data = payload }).Status);
        }

        elapsed = frameCount * 200;
        var result = recorder.Stop();
        Assert.True(result.Saved, result.ErrorMessage);
        return result.FilePath;
    }

    private static string FourCc(byte[] data, int offset) => Encoding.ASCII.GetString(data, offset, 4);

    private static string CreateTimedRecording(string directory, params (long TimestampMs, byte[] Data)[] frames)
    {
        long elapsed = 0;
        var recorder = SessionRecorder.Start(
            "Export PC",
            directory,
            "0.1.0-test",
            new DateTimeOffset(2026, 12, 26, 10, 0, 0, TimeSpan.Zero),
            () => elapsed);
        foreach (var frame in frames)
        {
            elapsed = frame.TimestampMs;
            Assert.Equal(
                SessionRecordingWriteStatus.Written,
                recorder.WriteFrame(new VideoFramePacket { Width = 320, Height = 180, Data = frame.Data }).Status);
        }

        elapsed = frames.Length == 0 ? 0 : frames[^1].TimestampMs + 500;
        var result = recorder.Stop();
        Assert.True(result.Saved, result.ErrorMessage);
        return result.FilePath;
    }

    private static byte[] CreateJpeg(int width, int height, SKColor color)
    {
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(color);
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 90);
        Assert.NotNull(data);
        return data.ToArray();
    }

    private static int FindBox(byte[] data, string fourCc, int start = 0)
    {
        var marker = Encoding.ASCII.GetBytes(fourCc);
        for (var i = start; i <= data.Length - 4; i++)
        {
            if (data.AsSpan(i, 4).SequenceEqual(marker))
            {
                return i;
            }
        }

        return -1;
    }

    [Fact]
    public void Export_WritesValidMjpegAviWithIndexAndAtomicMove()
    {
        var root = NewTempDir("avi-export");
        try
        {
            var recordingPath = CreateRecording(root);
            var recording = SessionRecordingFile.Open(recordingPath);
            var outputWithoutExtension = Path.Combine(root, "exported");
            var expectedOutput = outputWithoutExtension + ".avi";
            var progress = new List<double>();

            var result = RecordingAviExporter.Export(
                recording,
                outputWithoutExtension,
                new SyncProgress<double>(progress.Add));

            Assert.True(result.Success, result.ErrorMessage);
            Assert.False(result.Canceled);
            Assert.Equal(expectedOutput, result.OutputPath);
            Assert.Equal(3, result.FrameCount);
            Assert.Equal(new FileInfo(expectedOutput).Length, result.SizeBytes);
            Assert.True(File.Exists(expectedOutput));
            Assert.False(File.Exists(expectedOutput + ".part"));
            Assert.Equal(2, progress.Count(p => p < 100));
            Assert.Equal(100, progress[^1]);

            var bytes = File.ReadAllBytes(expectedOutput);
            Assert.Equal("RIFF", FourCc(bytes, 0));
            Assert.Equal(bytes.Length - 8, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4, 4)));
            Assert.Equal("AVI ", FourCc(bytes, 8));
            Assert.Equal("LIST", FourCc(bytes, 12));
            Assert.Equal("hdrl", FourCc(bytes, 20));
            Assert.Equal("avih", FourCc(bytes, 24));
            Assert.Equal(56, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(28, 4)));

            var avih = 32;
            Assert.Equal(200_000u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(avih, 4)));
            Assert.Equal(0x10u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(avih + 12, 4)));
            Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(avih + 16, 4)));
            Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(avih + 24, 4)));
            Assert.Equal(7u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(avih + 28, 4)));
            Assert.Equal(320u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(avih + 32, 4)));
            Assert.Equal(180u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(avih + 36, 4)));

            Assert.Equal("strh", FourCc(bytes, 88));
            Assert.Equal(56, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(92, 4)));
            Assert.Equal("vids", FourCc(bytes, 96));
            Assert.Equal("MJPG", FourCc(bytes, 100));
            Assert.Equal(200_000u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(96 + 20, 4)));
            Assert.Equal(1_000_000u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(96 + 24, 4)));
            Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(96 + 32, 4)));

            Assert.Equal("strf", FourCc(bytes, 152));
            Assert.Equal(40, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(156, 4)));
            Assert.Equal(40u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(160, 4)));
            Assert.Equal(320, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(164, 4)));
            Assert.Equal(180, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(168, 4)));
            Assert.Equal("MJPG", FourCc(bytes, 176));

            Assert.Equal("LIST", FourCc(bytes, 200));
            Assert.Equal("movi", FourCc(bytes, 208));
            var moviFourCcPosition = 208;
            var moviEnd = 208 + BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(204, 4));
            Assert.Equal("00dc", FourCc(bytes, 212));
            var frame1Length = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(216, 4));
            Assert.Equal(6, frame1Length);
            Assert.Equal([0xFF, 0xD8, 1, 2, 0xFF, 0xD9], bytes.AsSpan(220, 6).ToArray());

            Assert.Equal("idx1", FourCc(bytes, moviEnd));
            var indexSize = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(moviEnd + 4, 4));
            Assert.Equal(48, indexSize);
            var expectedSizes = new[] { 6, 7, 5 };
            for (var i = 0; i < 3; i++)
            {
                var entry = moviEnd + 8 + i * 16;
                Assert.Equal("00dc", FourCc(bytes, entry));
                Assert.Equal(0x10u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(entry + 4, 4)));
                var offset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(entry + 8, 4));
                var size = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(entry + 12, 4));
                Assert.Equal((uint)expectedSizes[i], size);
                Assert.Equal("00dc", FourCc(bytes, moviFourCcPosition + (int)offset));
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void Export_CancellationAndFailureCleanPartAndPreserveExistingOutput()
    {
        var root = NewTempDir("avi-export-cancel");
        try
        {
            var recordingPath = CreateRecording(root, frameCount: 5);
            var recording = SessionRecordingFile.Open(recordingPath);
            var outputPath = Path.Combine(root, "existing.avi");
            File.WriteAllText(outputPath, "old export");

            using var canceledCts = new CancellationTokenSource();
            canceledCts.Cancel();
            var canceled = RecordingAviExporter.Export(recording, outputPath, cancellationToken: canceledCts.Token);
            Assert.False(canceled.Success);
            Assert.True(canceled.Canceled);
            Assert.Equal("old export", File.ReadAllText(outputPath));
            Assert.False(File.Exists(outputPath + ".part"));

            var samePath = RecordingAviExporter.Export(recording, recordingPath);
            Assert.False(samePath.Success);
            Assert.Contains("different output file", samePath.ErrorMessage);
            Assert.False(File.Exists(recordingPath + ".part"));

            var missing = RecordingAviExporter.ExportFile(Path.Combine(root, "missing.drishtirec"), outputPath);
            Assert.False(missing.Success);
            Assert.Contains("Could not find file", missing.ErrorMessage);

            Assert.Equal("clip.avi", RecordingAviExporter.EnsureExtension("clip"));
            Assert.Equal("clip.AVI", RecordingAviExporter.EnsureExtension("clip.AVI"));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void ExportMov_WritesVariableFrameRateQuickTimeWithOriginalFrames()
    {
        var root = NewTempDir("mov-export");
        try
        {
            var payloads = new[]
            {
                new byte[] { 0xFF, 0xD8, 1, 2, 0xFF, 0xD9 },
                new byte[] { 0xFF, 0xD8, 3, 4, 5, 0xFF, 0xD9 },
                new byte[] { 0xFF, 0xD8, 6, 7, 8, 9, 0xFF, 0xD9 },
                new byte[] { 0xFF, 0xD8, 10, 11, 0xFF, 0xD9 },
            };
            var recordingPath = CreateTimedRecording(
                root,
                (0, payloads[0]),
                (100, payloads[1]),
                (350, payloads[2]),
                (1000, payloads[3]));
            var recording = SessionRecordingFile.Open(recordingPath);
            var outputWithoutExtension = Path.Combine(root, "exported-mov");
            var expectedOutput = outputWithoutExtension + ".mov";
            var progress = new List<double>();

            var result = RecordingMovExporter.Export(
                recording,
                outputWithoutExtension,
                options: null,
                new SyncProgress<double>(progress.Add));

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(expectedOutput, result.OutputPath);
            Assert.Equal(4, result.FrameCount);
            Assert.True(File.Exists(expectedOutput));
            Assert.False(File.Exists(expectedOutput + ".part"));
            Assert.Equal(100, progress[^1]);
            Assert.Equal("clip.mov", RecordingMovExporter.EnsureExtension("clip"));
            Assert.Equal("clip.MOV", RecordingMovExporter.EnsureExtension("clip.MOV"));

            var bytes = File.ReadAllBytes(expectedOutput);
            Assert.Equal(24, BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(0, 4)));
            Assert.Equal("ftyp", FourCc(bytes, 4));
            Assert.Equal("qt  ", FourCc(bytes, 8));
            Assert.Equal("qt  ", FourCc(bytes, 16));
            Assert.Equal("isom", FourCc(bytes, 20));
            Assert.Equal("mdat", FourCc(bytes, 28));
            var mdatSize = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(24, 4));
            Assert.Equal(8 + payloads.Sum(p => p.Length), mdatSize);
            var mdatData = 32;
            var expectedOffset = mdatData;
            foreach (var payload in payloads)
            {
                Assert.Equal(payload, bytes.AsSpan(expectedOffset, payload.Length).ToArray());
                expectedOffset += payload.Length;
            }

            var moovOffset = 24 + mdatSize;
            Assert.Equal("moov", FourCc(bytes, moovOffset + 4));
            var stts = FindBox(bytes, "stts", moovOffset);
            Assert.True(stts > 0);
            Assert.Equal(0u, BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(stts + 4, 4)));
            Assert.Equal(4u, BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(stts + 8, 4)));
            var expectedDurations = new uint[] { 100, 250, 650, 500 };
            for (var i = 0; i < expectedDurations.Length; i++)
            {
                var entry = stts + 12 + i * 8;
                Assert.Equal(1u, BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(entry, 4)));
                Assert.Equal(expectedDurations[i], BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(entry + 4, 4)));
            }

            var stsz = FindBox(bytes, "stsz", moovOffset);
            Assert.True(stsz > 0);
            Assert.Equal(4u, BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(stsz + 12, 4)));
            for (var i = 0; i < payloads.Length; i++)
            {
                Assert.Equal((uint)payloads[i].Length, BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(stsz + 16 + i * 4, 4)));
            }

            var stco = FindBox(bytes, "stco", moovOffset);
            Assert.True(stco > 0);
            Assert.Equal(1u, BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(stco + 8, 4)));
            Assert.Equal((uint)mdatData, BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(stco + 12, 4)));

            var jpeg = FindBox(bytes, "jpeg", moovOffset);
            Assert.True(jpeg > 0);
            Assert.Equal(320, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(jpeg + 28, 2)));
            Assert.Equal(180, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(jpeg + 30, 2)));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void ExportMov_ReencodesToCappedEvenDimensions()
    {
        var root = NewTempDir("mov-export-reencode");
        try
        {
            var frame1 = CreateJpeg(640, 360, SKColors.Red);
            var frame2 = CreateJpeg(640, 360, SKColors.Blue);
            var recordingPath = CreateTimedRecording(root, (0, frame1), (300, frame2));
            var recording = SessionRecordingFile.Open(recordingPath);
            var outputPath = Path.Combine(root, "reencoded.mov");

            var result = RecordingMovExporter.Export(
                recording,
                outputPath,
                new RecordingExportOptions { MaxDimension = 160, JpegQuality = 80 });

            Assert.True(result.Success, result.ErrorMessage);
            var bytes = File.ReadAllBytes(outputPath);
            var moov = FindBox(bytes, "moov");
            Assert.True(moov > 0);
            var jpeg = FindBox(bytes, "jpeg", moov);
            Assert.True(jpeg > 0);
            Assert.Equal(160, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(jpeg + 28, 2)));
            Assert.Equal(90, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(jpeg + 30, 2)));
            var stsz = FindBox(bytes, "stsz", moov);
            Assert.Equal(2u, BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(stsz + 12, 4)));
            var size1 = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(stsz + 16, 4));
            var size2 = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(stsz + 20, 4));
            Assert.True(size1 > 0 && size2 > 0);
            Assert.True(size1 < frame1.Length);
            Assert.True(size2 < frame2.Length);
            var mdat = 24;
            var mdatSize = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(mdat, 4));
            Assert.Equal(8 + (int)(size1 + size2), mdatSize);
            using var decoded1 = SKBitmap.Decode(bytes.AsSpan(32, (int)size1).ToArray());
            Assert.NotNull(decoded1);
            Assert.Equal(160, decoded1.Width);
            Assert.Equal(90, decoded1.Height);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void ExportMov_CancellationAndFailureCleanPartAndPreserveExistingOutput()
    {
        var root = NewTempDir("mov-export-cancel");
        try
        {
            var recordingPath = CreateRecording(root, frameCount: 5);
            var recording = SessionRecordingFile.Open(recordingPath);
            var outputPath = Path.Combine(root, "existing.mov");
            File.WriteAllText(outputPath, "old export");

            using var canceledCts = new CancellationTokenSource();
            canceledCts.Cancel();
            var canceled = RecordingMovExporter.Export(recording, outputPath, cancellationToken: canceledCts.Token);
            Assert.False(canceled.Success);
            Assert.True(canceled.Canceled);
            Assert.Equal("old export", File.ReadAllText(outputPath));
            Assert.False(File.Exists(outputPath + ".part"));

            var samePath = RecordingMovExporter.Export(recording, recordingPath);
            Assert.False(samePath.Success);
            Assert.Contains("different output file", samePath.ErrorMessage);
            Assert.False(File.Exists(recordingPath + ".part"));

            var badQuality = RecordingMovExporter.Export(recording, outputPath, new RecordingExportOptions { JpegQuality = 0 });
            Assert.False(badQuality.Success);
            Assert.Contains("JPEG quality", badQuality.ErrorMessage);
            Assert.Equal("old export", File.ReadAllText(outputPath));

            var missing = RecordingMovExporter.ExportFile(Path.Combine(root, "missing.drishtirec"), outputPath);
            Assert.False(missing.Success);
            Assert.Contains("Could not find file", missing.ErrorMessage);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task RecordingPlayerViewModel_ExportsMovAndMapsResolutionOptions()
    {
        TestUiDispatcher.WaitReady();
        var root = NewTempDir("player-mov-export");
        try
        {
            var recordingPath = CreateRecording(root);
            using var vm = new RecordingPlayerViewModel(recordingPath);
            Assert.Equal(new[] { "Original", "1920 px", "1280 px", "720 px" }, vm.ExportResolutionOptions);
            Assert.Equal("Original", vm.SelectedExportResolution);
            Assert.Equal(0, vm.CurrentExportOptions().MaxDimension);
            vm.SelectedExportResolution = "720 px";
            Assert.Equal(720, vm.CurrentExportOptions().MaxDimension);

            var outputPath = Path.Combine(root, "player-export.mov");
            var result = await vm.ExportMovAsync(outputPath, new RecordingExportOptions());

            Assert.True(result.Success, result.ErrorMessage);
            Assert.True(File.Exists(outputPath));
            Assert.False(File.Exists(outputPath + ".part"));
            Assert.False(vm.IsExporting);
            Assert.Equal(100, vm.ExportProgressPercent);
            Assert.True(vm.IsExportStatusSuccess);
            Assert.Contains("Exported 3 frames", vm.ExportStatusMessage);

            var failed = await vm.ExportMovAsync(recordingPath, new RecordingExportOptions());
            Assert.False(failed.Success);
            Assert.True(vm.IsExportStatusError);
            Assert.Contains("Export failed:", vm.ExportStatusMessage);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task RecordingPlayerViewModel_ExportsAviAndUpdatesStatus()
    {
        TestUiDispatcher.WaitReady();
        var root = NewTempDir("player-export");
        try
        {
            var recordingPath = CreateRecording(root);
            using var vm = new RecordingPlayerViewModel(recordingPath);
            Assert.True(vm.CanExport);
            Assert.Equal("Export AVI", vm.ExportButtonText);
            Assert.Equal("Export MOV", vm.ExportMovButtonText);
            Assert.False(vm.IsExporting);
            Assert.False(vm.HasExportStatus);
            Assert.False(vm.CancelExportCommand.CanExecute(null));

            var outputPath = Path.Combine(root, "player-export.avi");
            var result = await vm.ExportAviAsync(outputPath);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.True(File.Exists(outputPath));
            Assert.False(File.Exists(outputPath + ".part"));
            Assert.False(vm.IsExporting);
            Assert.Equal(100, vm.ExportProgressPercent);
            Assert.True(vm.HasExportStatus);
            Assert.True(vm.IsExportStatusSuccess);
            Assert.False(vm.IsExportStatusError);
            Assert.Contains("Exported 3 frames", vm.ExportStatusMessage);
            Assert.True(vm.CanExport);
            Assert.Equal("Export AVI", vm.ExportButtonText);
            Assert.False(vm.CancelExportCommand.CanExecute(null));

            var failed = await vm.ExportAviAsync(recordingPath);
            Assert.False(failed.Success);
            Assert.True(vm.IsExportStatusError);
            Assert.False(vm.IsExportStatusSuccess);
            Assert.Contains("Export failed:", vm.ExportStatusMessage);
            Assert.False(vm.IsExporting);
            Assert.True(vm.CanExport);
        }
        finally
        {
            TryDelete(root);
        }
    }
}
