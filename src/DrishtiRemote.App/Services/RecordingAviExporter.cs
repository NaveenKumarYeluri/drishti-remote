using System.Text;

namespace DrishtiRemote.App.Services;

public sealed record RecordingExportResult
{
    public bool Success { get; init; }
    public bool Canceled { get; init; }
    public string OutputPath { get; init; } = string.Empty;
    public int FrameCount { get; init; }
    public long SizeBytes { get; init; }
    public string? ErrorMessage { get; init; }

    public static RecordingExportResult Ok(string outputPath, int frameCount, long sizeBytes) => new()
    {
        Success = true,
        OutputPath = outputPath,
        FrameCount = frameCount,
        SizeBytes = sizeBytes,
    };

    public static RecordingExportResult Fail(string error, string outputPath = "") => new()
    {
        ErrorMessage = error,
        OutputPath = outputPath,
    };

    public static RecordingExportResult Cancelled(string outputPath = "") => new()
    {
        Canceled = true,
        OutputPath = outputPath,
    };
}

/// <summary>
/// Exports a <c>.drishtirec</c> session recording to a standard Motion JPEG AVI file. Frames are
/// copied from the recording unchanged (no re-encode), timing uses the recording duration
/// averaged over frames (AVI basic streams are constant-rate), and the first frame's dimensions
/// are used for the stream headers. Audio is never included because recordings are video-only.
/// </summary>
public static class RecordingAviExporter
{
    public const string FileExtension = ".avi";
    private const uint AviIndexFlag = 0x10u; // AVIF_HASINDEX
    private const uint AviiKeyframe = 0x10u; // AVIIF_KEYFRAME
    private const uint DefaultMicrosecondsPerFrame = 40_000; // 25 fps fallback

    public static string EnsureExtension(string path) =>
        path.EndsWith(FileExtension, StringComparison.OrdinalIgnoreCase) ? path : path + FileExtension;

    public static RecordingExportResult ExportFile(
        string recordingPath,
        string outputPath,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var recording = SessionRecordingFile.Open(recordingPath);
            return Export(recording, outputPath, progress, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return RecordingExportResult.Cancelled();
        }
        catch (Exception ex)
        {
            return RecordingExportResult.Fail(ex.Message);
        }
    }

    public static RecordingExportResult Export(
        SessionRecordingFile recording,
        string outputPath,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(recording);
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            return RecordingExportResult.Fail("Choose an output file.");
        }

        var frames = recording.Frames;
        if (frames.Count == 0)
        {
            return RecordingExportResult.Fail("This recording has no frames to export.");
        }

        string fullPath;
        try
        {
            var rawFullPath = Path.GetFullPath(outputPath.Trim());
            if (string.Equals(rawFullPath, Path.GetFullPath(recording.FilePath), StringComparison.OrdinalIgnoreCase))
            {
                return RecordingExportResult.Fail("Choose a different output file from the original recording.", rawFullPath);
            }

            fullPath = EnsureExtension(rawFullPath);
        }
        catch (Exception ex)
        {
            return RecordingExportResult.Fail($"The output path is not valid: {ex.Message}");
        }

        var parent = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(parent))
        {
            return RecordingExportResult.Fail("The output path is not valid.", fullPath);
        }

        var tempPath = fullPath + ".part";
        try
        {
            Directory.CreateDirectory(parent);
            cancellationToken.ThrowIfCancellationRequested();
            using (var stream = new FileStream(
                       tempPath,
                       FileMode.Create,
                       FileAccess.ReadWrite,
                       FileShare.None,
                       256 * 1024,
                       FileOptions.SequentialScan))
            using (var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true))
            {
                WriteAvi(recording, stream, writer, fullPath, progress, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempPath, fullPath, overwrite: true);
            var size = new FileInfo(fullPath).Length;
            progress?.Report(100);
            return RecordingExportResult.Ok(fullPath, frames.Count, size);
        }
        catch (OperationCanceledException)
        {
            TryDelete(tempPath);
            return RecordingExportResult.Cancelled(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException)
        {
            TryDelete(tempPath);
            return RecordingExportResult.Fail($"Could not export the recording: {ex.Message}", fullPath);
        }
        catch (Exception ex)
        {
            TryDelete(tempPath);
            return RecordingExportResult.Fail($"Could not export the recording: {ex.Message}", fullPath);
        }
    }

    private static void WriteAvi(
        SessionRecordingFile recording,
        FileStream stream,
        BinaryWriter writer,
        string outputPath,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var frames = recording.Frames;
        var first = frames[0];
        var width = first.Width;
        var height = first.Height;
        uint maxFrameBytes = 0;
        foreach (var frame in frames)
        {
            if (frame.Length > maxFrameBytes)
            {
                maxFrameBytes = (uint)Math.Min(int.MaxValue, frame.Length);
            }
        }

        var microsPerFrame = ComputeMicrosecondsPerFrame(recording.DurationMs, frames.Count);
        var maxBytesPerSecond = (uint)Math.Min(
            uint.MaxValue,
            (long)maxFrameBytes * 1_000_000L / Math.Max(1u, microsPerFrame));

        writer.Write(FourCc("RIFF"));
        var riffSizePosition = stream.Position;
        writer.Write(0u);
        writer.Write(FourCc("AVI "));

        writer.Write(FourCc("LIST"));
        var hdrlSizePosition = stream.Position;
        writer.Write(0u);
        writer.Write(FourCc("hdrl"));

        WriteChunk(stream, writer, "avih", w =>
        {
            w.Write(microsPerFrame);
            w.Write(maxBytesPerSecond);
            w.Write(0u); // dwPaddingGranularity
            w.Write(AviIndexFlag);
            w.Write((uint)frames.Count);
            w.Write(0u); // dwInitialFrames
            w.Write(1u); // dwStreams
            w.Write(maxFrameBytes);
            w.Write((uint)Math.Clamp(width, 0, ushort.MaxValue));
            w.Write((uint)Math.Clamp(height, 0, ushort.MaxValue));
            w.Write(0u);
            w.Write(0u);
            w.Write(0u);
            w.Write(0u);
        });

        WriteChunk(stream, writer, "strh", w =>
        {
            w.Write(FourCc("vids"));
            w.Write(FourCc("MJPG"));
            w.Write(0u); // dwFlags
            w.Write((ushort)0); // wPriority
            w.Write((ushort)0); // wLanguage
            w.Write(0u); // dwInitialFrames
            w.Write(microsPerFrame); // dwScale
            w.Write(1_000_000u); // dwRate -> microsPerFrame per frame
            w.Write(0u); // dwStart
            w.Write((uint)frames.Count); // dwLength
            w.Write(maxFrameBytes);
            w.Write(uint.MaxValue); // dwQuality (-1 default)
            w.Write(0u); // dwSampleSize
            w.Write((short)0);
            w.Write((short)0);
            w.Write((short)Math.Clamp(width, 0, short.MaxValue));
            w.Write((short)Math.Clamp(height, 0, short.MaxValue));
        });

        WriteChunk(stream, writer, "strf", w =>
        {
            w.Write(40u); // biSize
            w.Write(width);
            w.Write(height);
            w.Write((ushort)1); // biPlanes
            w.Write((ushort)24); // biBitCount (MJPEG convention)
            w.Write(FourCc("MJPG")); // biCompression
            w.Write((uint)Math.Min(uint.MaxValue, (long)Math.Max(0, width) * Math.Max(0, height) * 3));
            w.Write(0);
            w.Write(0);
            w.Write(0u);
            w.Write(0u);
        });

        PatchChunkSize(stream, writer, hdrlSizePosition);

        writer.Write(FourCc("LIST"));
        var moviSizePosition = stream.Position;
        writer.Write(0u);
        writer.Write(FourCc("movi"));
        var moviDataStart = stream.Position;
        var index = new List<(uint Offset, uint Size)>(frames.Count);

        for (var i = 0; i < frames.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var data = recording.ReadFrameData(i);
            if (data.Length == 0 || data.Length > SessionRecordingConstants.MaxFrameBytes)
            {
                throw new InvalidDataException("A recording frame is not valid.");
            }

            var chunkPosition = stream.Position;
            var offset = (uint)(chunkPosition - moviDataStart + 4); // relative to the 'movi' FourCC
            writer.Write(FourCc("00dc"));
            writer.Write((uint)data.Length);
            writer.Write(data);
            if ((data.Length & 1) != 0)
            {
                writer.Write((byte)0);
            }

            index.Add((offset, (uint)data.Length));
            progress?.Report((i + 1) * 100.0 / frames.Count);
        }

        PatchChunkSize(stream, writer, moviSizePosition);

        writer.Write(FourCc("idx1"));
        writer.Write((uint)(index.Count * 16));
        foreach (var entry in index)
        {
            writer.Write(FourCc("00dc"));
            writer.Write(AviiKeyframe);
            writer.Write(entry.Offset);
            writer.Write(entry.Size);
        }

        PatchChunkSize(stream, writer, riffSizePosition);
        writer.Flush();
        stream.Flush();
        _ = outputPath;
    }

    private static void WriteChunk(FileStream stream, BinaryWriter writer, string fourCc, Action<BinaryWriter> writeBody)
    {
        writer.Write(FourCc(fourCc));
        var sizePosition = stream.Position;
        writer.Write(0u);
        writeBody(writer);
        PatchChunkSize(stream, writer, sizePosition);
    }

    private static void PatchChunkSize(FileStream stream, BinaryWriter writer, long sizePosition)
    {
        var end = stream.Position;
        writer.Flush();
        stream.Position = sizePosition;
        writer.Write((uint)(end - (sizePosition + 4)));
        writer.Flush();
        stream.Position = end;
    }

    private static byte[] FourCc(string value)
    {
        if (value.Length != 4)
        {
            throw new ArgumentException("A FourCC must have four characters.", nameof(value));
        }

        return Encoding.ASCII.GetBytes(value);
    }

    private static uint ComputeMicrosecondsPerFrame(long durationMs, int frameCount)
    {
        if (durationMs <= 0 || frameCount <= 0)
        {
            return DefaultMicrosecondsPerFrame;
        }

        var micros = Math.Round(durationMs * 1000.0 / frameCount);
        return (uint)Math.Clamp((long)micros, 1, 1_000_000);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best effort cleanup of the partial export.
        }
    }
}
