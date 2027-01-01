using System.Buffers.Binary;
using System.Text;
using DrishtiRemote.App.Services;
using DrishtiRemote.App.ViewModels;
using DrishtiRemote.Core.Protocol;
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
