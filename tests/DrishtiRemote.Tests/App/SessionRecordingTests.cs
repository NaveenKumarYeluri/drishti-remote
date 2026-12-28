using System.Buffers.Binary;
using System.Text;
using DrishtiRemote.App.Services;
using DrishtiRemote.App.ViewModels;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Storage;
using static DrishtiRemote.Tests.App.ViewModelTestHarness;

namespace DrishtiRemote.Tests.App;

public class SessionRecorderTests
{
    private static VideoFramePacket Frame(int width, int height, byte[] data, int id = 1) => new()
    {
        Width = width,
        Height = height,
        Data = data,
        FrameId = id,
    };

    private static string CreateSampleRecording(string directory, string? fileName = null, string hostName = "Office PC")
    {
        long elapsed = 0;
        var recorder = SessionRecorder.Start(
            hostName,
            directory,
            "0.1.0-test",
            new DateTimeOffset(2026, 12, 26, 10, 0, 0, TimeSpan.Zero),
            () => elapsed,
            fileName);
        Assert.Equal(SessionRecordingWriteStatus.Written, recorder.WriteFrame(Frame(320, 180, [1, 2, 3])).Status);
        elapsed = 400;
        Assert.Equal(SessionRecordingWriteStatus.Written, recorder.WriteFrame(Frame(640, 360, [4, 5, 6, 7])).Status);
        elapsed = 1000;
        var result = recorder.Stop();
        Assert.True(result.Saved, result.ErrorMessage);
        return result.FilePath;
    }

    [Fact]
    public void Recorder_WritesFramesMetadataFooterAndReaderVerifiesThem()
    {
        var root = NewTempDir("recorder-write");
        try
        {
            var startedUtc = DateTimeOffset.UtcNow.AddMinutes(-5);
            long elapsed = 0;
            var recorder = SessionRecorder.Start("Office PC", root, "0.1.0-test", startedUtc, () => elapsed);

            Assert.True(recorder.IsRecording);
            Assert.Equal("Office PC", recorder.HostName);
            Assert.Equal("0.1.0-test", recorder.AppVersion);
            Assert.Equal(startedUtc, recorder.StartedUtc);
            Assert.Equal(0, recorder.FrameCount);
            Assert.EndsWith(SessionRecordingConstants.FileExtension, recorder.FilePath);
            Assert.StartsWith("session-", Path.GetFileName(recorder.FilePath));
            Assert.True(File.Exists(recorder.FilePath + ".part"));
            Assert.False(File.Exists(recorder.FilePath));

            var frameA = new byte[] { 10, 11, 12, 13, 14 };
            var frameB = new byte[] { 20, 21, 22, 23 };
            var frameC = new byte[] { 30, 31 };
            Assert.Equal(SessionRecordingWriteStatus.Written, recorder.WriteFrame(Frame(320, 180, frameA, 1)).Status);
            elapsed = 100;
            Assert.Equal(SessionRecordingWriteStatus.Written, recorder.WriteFrame(Frame(640, 360, frameB, 2)).Status);
            elapsed = 250;
            Assert.Equal(SessionRecordingWriteStatus.Written, recorder.WriteFrame(Frame(320, 180, frameC, 3)).Status);
            Assert.Equal(3, recorder.FrameCount);

            elapsed = 1200;
            var result = recorder.Stop();

            Assert.True(result.Saved, result.ErrorMessage);
            Assert.Equal(recorder.FilePath, result.FilePath);
            Assert.Equal(3, result.FrameCount);
            Assert.Equal(TimeSpan.FromMilliseconds(1200), result.Duration);
            Assert.True(File.Exists(result.FilePath));
            Assert.Equal(new FileInfo(result.FilePath).Length, result.SizeBytes);
            Assert.False(File.Exists(result.FilePath + ".part"));
            Assert.False(recorder.IsRecording);

            var recording = SessionRecordingFile.Open(result.FilePath);
            Assert.Equal("Office PC", recording.Metadata.HostName);
            Assert.Equal("0.1.0-test", recording.Metadata.AppVersion);
            Assert.Equal(SessionRecordingConstants.FormatVersion, recording.Metadata.Format);
            Assert.Equal(startedUtc, recording.Metadata.StartedUtc);
            Assert.Equal(1200, recording.DurationMs);
            Assert.Equal(3, recording.Frames.Count);
            Assert.True(recording.EndedUtc >= startedUtc);
            Assert.Equal(new FileInfo(result.FilePath).Length, recording.SizeBytes);
            Assert.Equal(new long[] { 0, 100, 250 }, recording.Frames.Select(f => f.TimestampMs).ToArray());
            Assert.Equal([320, 640, 320], recording.Frames.Select(f => f.Width).ToArray());
            Assert.Equal([180, 360, 180], recording.Frames.Select(f => f.Height).ToArray());
            Assert.Equal(frameA, recording.ReadFrameData(0));
            Assert.Equal(frameB, recording.ReadFrameData(1));
            Assert.Equal(frameC, recording.ReadFrameData(2));
            Assert.Throws<ArgumentOutOfRangeException>(() => recording.ReadFrameData(3));

            // Stopping twice returns the same finalized result.
            var secondStop = recorder.Stop();
            Assert.True(secondStop.Saved);
            Assert.Equal(result.FilePath, secondStop.FilePath);
            Assert.Equal(3, secondStop.FrameCount);
            recorder.Dispose();

            Assert.True(SessionRecordingFile.TryReadSummary(result.FilePath, out var summary));
            Assert.NotNull(summary);
            Assert.Equal(Path.GetFileName(result.FilePath), summary!.FileName);
            Assert.Equal("Office PC", summary.HostName);
            Assert.Equal(startedUtc, summary.StartedUtc);
            Assert.Equal(result.SizeBytes, summary.SizeBytes);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void Recorder_NoFramesRemovesPartialAndReportsNotSaved()
    {
        var root = NewTempDir("recorder-empty");
        try
        {
            long elapsed = 0;
            var recorder = SessionRecorder.Start("Empty PC", root, "0.1.0-test", null, () => elapsed);
            elapsed = 75;
            var result = recorder.Stop();

            Assert.False(result.Saved);
            Assert.Null(result.ErrorMessage);
            Assert.Equal(0, result.FrameCount);
            Assert.Equal(TimeSpan.FromMilliseconds(75), result.Duration);
            Assert.Equal(string.Empty, result.FilePath);
            Assert.Empty(Directory.GetFiles(root));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void Recorder_RejectsInvalidFramesWhileStayingActive()
    {
        var root = NewTempDir("recorder-invalid-frame");
        try
        {
            var recorder = SessionRecorder.Start("PC", root, "0.1.0-test");
            var empty = recorder.WriteFrame(Frame(320, 180, []));
            Assert.Equal(SessionRecordingWriteStatus.Failed, empty.Status);
            Assert.Contains("could not be recorded", empty.ErrorMessage);
            Assert.Equal(SessionRecordingWriteStatus.Failed, recorder.WriteFrame(Frame(0, 180, [1])).Status);
            Assert.Equal(SessionRecordingWriteStatus.Failed, recorder.WriteFrame(Frame(320, 0, [1])).Status);
            Assert.Equal(0, recorder.FrameCount);
            Assert.True(recorder.IsRecording);

            Assert.Equal(SessionRecordingWriteStatus.Written, recorder.WriteFrame(Frame(320, 180, [9, 8, 7])).Status);
            var result = recorder.Stop();
            Assert.True(result.Saved, result.ErrorMessage);
            Assert.Equal(1, result.FrameCount);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void Recorder_UsesUniqueNamesAndExplicitExtension()
    {
        var root = NewTempDir("recorder-names");
        try
        {
            var startedUtc = new DateTimeOffset(2026, 12, 26, 10, 0, 0, TimeSpan.Zero);
            var first = SessionRecorder.Start("PC", root, "0.1.0-test", startedUtc);
            Assert.Equal(SessionRecordingWriteStatus.Written, first.WriteFrame(Frame(320, 180, [1])).Status);
            var firstResult = first.Stop();
            Assert.True(firstResult.Saved);

            var second = SessionRecorder.Start("PC", root, "0.1.0-test", startedUtc);
            Assert.Equal(SessionRecordingWriteStatus.Written, second.WriteFrame(Frame(320, 180, [2])).Status);
            var secondResult = second.Stop();
            Assert.True(secondResult.Saved);
            Assert.NotEqual(firstResult.FilePath, secondResult.FilePath);
            Assert.EndsWith("-2" + SessionRecordingConstants.FileExtension, secondResult.FilePath);

            Assert.Equal("clip.drishtirec", SessionRecorder.EnsureExtension("clip"));
            Assert.Equal("clip.DRISHTIREC", SessionRecorder.EnsureExtension("clip.DRISHTIREC"));
            var explicitPath = Path.Combine(root, "custom-name");
            var explicitRecorder = SessionRecorder.Start("PC", root, "0.1.0-test", startedUtc, filePath: SessionRecorder.EnsureExtension(explicitPath));
            Assert.Equal(explicitPath + SessionRecordingConstants.FileExtension, explicitRecorder.FilePath);
            Assert.Equal(SessionRecordingWriteStatus.Written, explicitRecorder.WriteFrame(Frame(320, 180, [3])).Status);
            Assert.True(explicitRecorder.Stop().Saved);
            Assert.True(File.Exists(explicitPath + SessionRecordingConstants.FileExtension));

            var existingError = Record.Exception(() =>
                SessionRecorder.Start("PC", root, "0.1.0-test", startedUtc, filePath: explicitPath + SessionRecordingConstants.FileExtension));
            Assert.IsType<IOException>(existingError);
            Assert.False(File.Exists(explicitPath + SessionRecordingConstants.FileExtension + ".part"));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void Recorder_DisposeFinalizesActiveRecording()
    {
        var root = NewTempDir("recorder-dispose");
        try
        {
            long elapsed = 0;
            var recorder = SessionRecorder.Start("PC", root, "0.1.0-test", null, () => elapsed);
            Assert.Equal(SessionRecordingWriteStatus.Written, recorder.WriteFrame(Frame(320, 180, [1, 2])).Status);
            elapsed = 300;
            var path = recorder.FilePath;
            recorder.Dispose();

            Assert.False(recorder.IsRecording);
            Assert.True(File.Exists(path));
            Assert.False(File.Exists(path + ".part"));
            var recording = SessionRecordingFile.Open(path);
            Assert.Single(recording.Frames);
            Assert.Equal(300, recording.DurationMs);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void Reader_RejectsCorruptTruncatedAndUnsupportedFiles()
    {
        var root = NewTempDir("reader-corrupt");
        try
        {
            var validPath = CreateSampleRecording(root);
            var valid = File.ReadAllBytes(validPath);

            var garbagePath = Path.Combine(root, "garbage" + SessionRecordingConstants.FileExtension);
            File.WriteAllText(garbagePath, "this is not a recording");
            Assert.Throws<InvalidDataException>(() => SessionRecordingFile.Open(garbagePath));
            Assert.False(SessionRecordingFile.TryReadSummary(garbagePath, out _));

            var emptyPath = Path.Combine(root, "empty" + SessionRecordingConstants.FileExtension);
            File.WriteAllBytes(emptyPath, []);
            Assert.Throws<InvalidDataException>(() => SessionRecordingFile.Open(emptyPath));

            var badMagic = (byte[])valid.Clone();
            badMagic[0] = (byte)'X';
            var badMagicPath = Path.Combine(root, "bad-magic" + SessionRecordingConstants.FileExtension);
            File.WriteAllBytes(badMagicPath, badMagic);
            var badMagicError = Assert.Throws<InvalidDataException>(() => SessionRecordingFile.Open(badMagicPath));
            Assert.Contains("not a Drishti Remote recording", badMagicError.Message);
            Assert.False(SessionRecordingFile.TryReadSummary(badMagicPath, out _));

            var truncatedPath = Path.Combine(root, "truncated" + SessionRecordingConstants.FileExtension);
            File.WriteAllBytes(truncatedPath, valid[..^5]);
            var truncatedError = Assert.Throws<InvalidDataException>(() => SessionRecordingFile.Open(truncatedPath));
            Assert.Contains("incomplete or damaged", truncatedError.Message);

            var badCount = (byte[])valid.Clone();
            badCount[^4] = 99; // footer frameCount no longer matches parsed frames
            var badCountPath = Path.Combine(root, "bad-count" + SessionRecordingConstants.FileExtension);
            File.WriteAllBytes(badCountPath, badCount);
            var badCountError = Assert.Throws<InvalidDataException>(() => SessionRecordingFile.Open(badCountPath));
            Assert.Contains("footer is not valid", badCountError.Message);

            var trailingPath = Path.Combine(root, "trailing" + SessionRecordingConstants.FileExtension);
            File.WriteAllBytes(trailingPath, [.. valid, 0]);
            var trailingError = Assert.Throws<InvalidDataException>(() => SessionRecordingFile.Open(trailingPath));
            Assert.Contains("trailing data", trailingError.Message);

            var unsupportedPath = Path.Combine(root, "unsupported" + SessionRecordingConstants.FileExtension);
            WriteRawHeader(unsupportedPath, "{\"format\":99,\"hostName\":\"PC\",\"startedUtc\":\"2026-12-26T10:00:00Z\"}");
            var unsupportedError = Assert.Throws<InvalidDataException>(() => SessionRecordingFile.Open(unsupportedPath));
            Assert.Contains("unsupported version", unsupportedError.Message);
            Assert.False(SessionRecordingFile.TryReadSummary(unsupportedPath, out _));

            var badJsonPath = Path.Combine(root, "bad-json" + SessionRecordingConstants.FileExtension);
            WriteRawHeader(badJsonPath, "{not json");
            var badJsonError = Assert.Throws<InvalidDataException>(() => SessionRecordingFile.Open(badJsonPath));
            Assert.Contains("metadata is not valid", badJsonError.Message);

            Assert.Throws<FileNotFoundException>(() => SessionRecordingFile.Open(Path.Combine(root, "missing" + SessionRecordingConstants.FileExtension)));
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static void WriteRawHeader(string path, string metadataJson)
    {
        var json = Encoding.UTF8.GetBytes(metadataJson);
        using var stream = new MemoryStream();
        stream.Write(SessionRecordingConstants.Magic);
        stream.WriteByte(SessionRecordingConstants.RecordMetadata);
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, json.Length);
        stream.Write(length);
        stream.Write(json);
        using var footer = new MemoryStream();
        using (var writer = new BinaryWriter(footer, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(SessionRecordingConstants.RecordFooter);
            writer.Write(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            writer.Write(0L);
            writer.Write(0);
        }

        footer.Position = 0;
        footer.CopyTo(stream);
        File.WriteAllBytes(path, stream.ToArray());
    }
}

public class RecordingPlayerViewModelTests
{
    private static string CreatePlayerRecording(string directory, string hostName = "Studio PC")
    {
        long elapsed = 0;
        var recorder = SessionRecorder.Start(
            hostName,
            directory,
            "0.1.0-test",
            new DateTimeOffset(2026, 12, 26, 10, 0, 0, TimeSpan.Zero),
            () => elapsed);
        Assert.Equal(SessionRecordingWriteStatus.Written, recorder.WriteFrame(new VideoFramePacket { Width = 320, Height = 180, Data = [1, 1, 1] }).Status);
        elapsed = 1000;
        Assert.Equal(SessionRecordingWriteStatus.Written, recorder.WriteFrame(new VideoFramePacket { Width = 640, Height = 360, Data = [2, 2, 2, 2] }).Status);
        elapsed = 2500;
        Assert.Equal(SessionRecordingWriteStatus.Written, recorder.WriteFrame(new VideoFramePacket { Width = 320, Height = 180, Data = [3, 3, 3] }).Status);
        var result = recorder.Stop();
        Assert.True(result.Saved, result.ErrorMessage);
        return result.FilePath;
    }

    [Fact]
    public void Constructor_LoadsMetadataAndInitialFrame()
    {
        TestUiDispatcher.WaitReady();
        var root = NewTempDir("player-open");
        try
        {
            var path = CreatePlayerRecording(root);
            using var vm = new RecordingPlayerViewModel(path);

            Assert.Equal(path, vm.FilePath);
            Assert.Equal($"Recording \u2014 {Path.GetFileName(path)}", vm.WindowTitle);
            Assert.Equal("Studio PC", vm.HeaderTitle);
            Assert.Contains("3 frames", vm.HeaderSubtitle);
            Assert.Contains("0:02", vm.HeaderSubtitle);
            Assert.Equal(2500, vm.DurationMs);
            Assert.Equal(0, vm.PositionMs);
            Assert.Equal("0:00 / 0:02", vm.PositionText);
            Assert.Equal(0, vm.CurrentFrameIndex);
            Assert.Equal("320\u00D7180", vm.FrameInfoText);
            Assert.False(vm.IsPlaying);
            Assert.Equal("Play", vm.PlayPauseButtonText);
            Assert.True(vm.TogglePlayCommand.CanExecute(null));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void Playback_AdvancesThroughFramesAndStopsAtEnd()
    {
        TestUiDispatcher.WaitReady();
        var root = NewTempDir("player-play");
        try
        {
            var path = CreatePlayerRecording(root);
            using var vm = new RecordingPlayerViewModel(path);

            vm.TogglePlayCommand.Execute(null);
            Assert.True(vm.IsPlaying);
            Assert.Equal("Pause", vm.PlayPauseButtonText);

            vm.Advance(TimeSpan.FromMilliseconds(500));
            Assert.Equal(500, vm.PositionMs);
            Assert.Equal(0, vm.CurrentFrameIndex);
            Assert.Equal("0:00 / 0:02", vm.PositionText);

            vm.Advance(TimeSpan.FromMilliseconds(600));
            Assert.Equal(1100, vm.PositionMs);
            Assert.Equal(1, vm.CurrentFrameIndex);
            Assert.Equal("640\u00D7360", vm.FrameInfoText);
            Assert.Equal("0:01 / 0:02", vm.PositionText);

            vm.Advance(TimeSpan.FromMilliseconds(600));
            Assert.Equal(1700, vm.PositionMs);
            Assert.Equal(1, vm.CurrentFrameIndex);

            vm.Advance(TimeSpan.FromMilliseconds(1300));
            Assert.Equal(2500, vm.PositionMs);
            Assert.Equal(2, vm.CurrentFrameIndex);
            Assert.Equal("320\u00D7180", vm.FrameInfoText);
            Assert.False(vm.IsPlaying);
            Assert.Equal("Play", vm.PlayPauseButtonText);
            Assert.Equal("0:02 / 0:02", vm.PositionText);

            vm.Advance(TimeSpan.FromMilliseconds(500));
            Assert.Equal(2500, vm.PositionMs);
            Assert.False(vm.IsPlaying);

            // Playing from the end restarts at the first frame.
            vm.TogglePlayCommand.Execute(null);
            Assert.True(vm.IsPlaying);
            Assert.Equal(0, vm.PositionMs);
            Assert.Equal(0, vm.CurrentFrameIndex);
            Assert.Equal("0:00 / 0:02", vm.PositionText);

            vm.TogglePlayCommand.Execute(null);
            Assert.False(vm.IsPlaying);
            vm.Advance(TimeSpan.FromMilliseconds(500));
            Assert.Equal(0, vm.PositionMs);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void Seek_UpdatesFrameAndRespectsBounds()
    {
        TestUiDispatcher.WaitReady();
        var root = NewTempDir("player-seek");
        try
        {
            var path = CreatePlayerRecording(root);
            using var vm = new RecordingPlayerViewModel(path);

            vm.PositionMs = 1000;
            Assert.Equal(1, vm.CurrentFrameIndex);
            Assert.Equal("640\u00D7360", vm.FrameInfoText);
            Assert.Equal("0:01 / 0:02", vm.PositionText);

            vm.PositionMs = 2499;
            Assert.Equal(1, vm.CurrentFrameIndex);
            vm.PositionMs = 2500;
            Assert.Equal(2, vm.CurrentFrameIndex);
            vm.PositionMs = 9999;
            Assert.Equal(2500, vm.PositionMs);
            vm.PositionMs = -50;
            Assert.Equal(0, vm.PositionMs);
            Assert.Equal("0:00 / 0:02", vm.PositionText);
            Assert.Equal(0, vm.CurrentFrameIndex);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void Constructor_InvalidRecordingThrowsInvalidDataException()
    {
        TestUiDispatcher.WaitReady();
        var root = NewTempDir("player-invalid");
        try
        {
            var bad = Path.Combine(root, "bad" + SessionRecordingConstants.FileExtension);
            File.WriteAllText(bad, "not a recording");
            Assert.Throws<InvalidDataException>(() => new RecordingPlayerViewModel(bad));
        }
        finally
        {
            TryDelete(root);
        }
    }
}

public class RecordingsViewModelTests
{
    private static string CreateRecordingFile(string directory, string fileName, string hostName, DateTimeOffset startedUtc, int frames = 1)
    {
        long elapsed = 0;
        var recorder = SessionRecorder.Start(
            hostName,
            directory,
            "0.1.0-test",
            startedUtc,
            () => elapsed,
            Path.Combine(directory, fileName));
        for (var i = 0; i < frames; i++)
        {
            elapsed = i * 100;
            Assert.Equal(
                SessionRecordingWriteStatus.Written,
                recorder.WriteFrame(new VideoFramePacket { Width = 320, Height = 180, Data = [(byte)(i + 1)] }).Status);
        }

        elapsed += 100;
        var result = recorder.Stop();
        Assert.True(result.Saved, result.ErrorMessage);
        return result.FilePath;
    }

    [Fact]
    public void Refresh_ListsValidRecordingsNewestFirstAndSkipsInvalidFiles()
    {
        var root = NewTempDir("recordings-list");
        try
        {
            var alphaStart = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
            var betaStart = new DateTimeOffset(2026, 12, 26, 11, 30, 0, TimeSpan.Zero);
            var alphaPath = CreateRecordingFile(root, "alpha.drishtirec", "Alpha PC", alphaStart);
            var betaPath = CreateRecordingFile(root, "beta.drishtirec", "Beta PC", betaStart, frames: 2);
            File.WriteAllText(Path.Combine(root, "corrupt.drishtirec"), "broken");
            File.WriteAllText(Path.Combine(root, "in-progress.drishtirec.part"), "partial");
            File.WriteAllText(Path.Combine(root, "notes.txt"), "ignore");

            var vm = new RecordingsViewModel(root);
            vm.Refresh();

            Assert.Equal(root, vm.DirectoryPath);
            Assert.True(vm.HasItems);
            Assert.False(vm.IsEmpty);
            Assert.Equal(2, vm.Items.Count);
            Assert.Equal(betaPath, vm.Items[0].FilePath);
            Assert.Equal("beta.drishtirec", vm.Items[0].FileName);
            Assert.Equal("Beta PC", vm.Items[0].HostName);
            Assert.Equal(betaStart, vm.Items[0].StartedUtc);
            Assert.Equal(new FileInfo(betaPath).Length, vm.Items[0].SizeBytes);
            Assert.Contains("Beta PC", vm.Items[0].DetailText);
            Assert.Contains(vm.Items[0].StartedText, vm.Items[0].DetailText);
            Assert.Equal(alphaPath, vm.Items[1].FilePath);
            Assert.Equal("Alpha PC", vm.Items[1].HostName);

            var gammaPath = CreateRecordingFile(root, "gamma.drishtirec", "Gamma PC", betaStart.AddDays(1));
            vm.RefreshCommand.Execute(null);
            Assert.Equal(3, vm.Items.Count);
            Assert.Equal(gammaPath, vm.Items[0].FilePath);
            Assert.Equal("Gamma PC", vm.Items[0].HostName);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void Refresh_MissingDirectoryIsEmptyAndEnsureDirectoryCreatesIt()
    {
        var root = NewTempDir("recordings-missing");
        try
        {
            var missing = Path.Combine(root, "not-created-yet");
            var vm = new RecordingsViewModel(missing);

            Assert.Empty(vm.Items);
            Assert.True(vm.IsEmpty);
            Assert.False(vm.HasItems);
            Assert.False(Directory.Exists(missing));

            var created = vm.EnsureDirectory();
            Assert.Equal(missing, created);
            Assert.True(Directory.Exists(missing));

            vm.ReportPlaybackError("That recording file is damaged.");
            Assert.True(vm.HasStatus);
            Assert.True(vm.IsStatusError);
            Assert.Equal("That recording file is damaged.", vm.StatusMessage);

            vm.Refresh();
            Assert.False(vm.HasStatus);
            Assert.False(vm.IsStatusError);
            Assert.Equal(string.Empty, vm.StatusMessage);

            vm.ReportFolderError("Could not open the recordings folder.");
            Assert.True(vm.IsStatusError);
            Assert.Equal("Could not open the recordings folder.", vm.StatusMessage);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void SettingsViewModel_UsesInjectedRecordingsDirectory()
    {
        TestUiDispatcher.WaitReady();
        var root = NewTempDir("recordings-settings");
        try
        {
            var settings = AppSettings.CreateDefault();
            var vm = new SettingsViewModel(
                () => settings,
                () => Task.CompletedTask,
                () => { },
                recordingsDirectory: root);
            try
            {
                Assert.Equal(root, vm.Recordings.DirectoryPath);
                Assert.True(vm.Recordings.IsEmpty);

                CreateRecordingFile(root, "listed.drishtirec", "Office PC", DateTimeOffset.UtcNow);
                vm.LoadFromSettings();
                var row = Assert.Single(vm.Recordings.Items);
                Assert.Equal("listed.drishtirec", row.FileName);
            }
            finally
            {
                vm.Dispose();
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void DefaultRecordingsDirectory_LivesUnderVideosDrishtiRemote()
    {
        var directory = SessionRecordingConstants.DefaultRecordingsDirectory;
        Assert.EndsWith(Path.Combine("DrishtiRemote", "Recordings"), directory, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(directory, new RecordingsViewModel().DirectoryPath);
    }

    [Fact]
    public void VisibleLimit_ShowsLatestAndKeepsOlderInFolder()
    {
        var root = NewTempDir("recordings-limit");
        try
        {
            var start = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
            for (var i = 0; i < 12; i++)
            {
                CreateRecordingFile(root, $"rec-{i:D2}.drishtirec", "PC", start.AddMinutes(i));
            }

            var vm = new RecordingsViewModel(root, visibleLimit: 5);
            Assert.Equal(5, vm.VisibleLimit);
            Assert.Equal(5, vm.Items.Count);
            Assert.Equal(12, vm.TotalCount);
            Assert.True(vm.IsTruncated);
            Assert.Equal("rec-11.drishtirec", vm.Items[0].FileName);
            Assert.Equal("rec-07.drishtirec", vm.Items[4].FileName);
            Assert.Contains("latest 5 of 12", vm.SummaryText);
            Assert.Equal(12, Directory.GetFiles(root, "*.drishtirec").Length);

            vm.SetVisibleLimit(10);
            Assert.Equal(10, vm.Items.Count);
            Assert.Equal("rec-02.drishtirec", vm.Items[9].FileName);

            vm.SetVisibleLimit(20);
            Assert.Equal(12, vm.Items.Count);
            Assert.False(vm.IsTruncated);
            Assert.Equal("Showing 12 recordings.", vm.SummaryText);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void DeleteRecording_RemovesFileInsideFolderAndRejectsOutsidePaths()
    {
        var root = NewTempDir("recordings-delete");
        var outsideRoot = NewTempDir("recordings-outside");
        try
        {
            var keep = CreateRecordingFile(root, "keep.drishtirec", "PC", new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero));
            var remove = CreateRecordingFile(root, "remove.drishtirec", "PC", new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero));
            var outside = CreateRecordingFile(outsideRoot, "outside.drishtirec", "PC", new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero));

            var vm = new RecordingsViewModel(root);
            Assert.Equal(2, vm.Items.Count);
            Assert.True(vm.DeleteRecording(remove));
            Assert.False(File.Exists(remove));
            Assert.True(File.Exists(keep));
            Assert.Single(vm.Items);
            Assert.Equal("Recording deleted.", vm.StatusMessage);
            Assert.False(vm.IsStatusError);

            Assert.False(vm.DeleteRecording(outside));
            Assert.True(File.Exists(outside));
            Assert.True(vm.IsStatusError);
            Assert.Equal("Could not delete the recording.", vm.StatusMessage);

            Assert.False(vm.DeleteRecording(remove));
            Assert.True(vm.IsStatusError);
        }
        finally
        {
            TryDelete(root);
            TryDelete(outsideRoot);
        }
    }
}
