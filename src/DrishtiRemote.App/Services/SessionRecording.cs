using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using DrishtiRemote.Core.Protocol;

namespace DrishtiRemote.App.Services;

/// <summary>On-disk format for viewer session recordings (.drishtirec) and shared limits.</summary>
public static class SessionRecordingConstants
{
    public const string FileExtension = ".drishtirec";
    public const string PartialExtension = ".part";
    public const int FormatVersion = 1;
    public const int MaxFrameBytes = 16 * 1024 * 1024;
    public const int MaxMetadataBytes = 64 * 1024;
    public const int MaxFrames = 500_000;
    public const long MaxFileBytes = 4L * 1024 * 1024 * 1024;
    public const byte RecordMetadata = 0;
    public const byte RecordFrame = 1;
    public const byte RecordFooter = 2;

    public static ReadOnlySpan<byte> Magic => "DRIREC01"u8;

    /// <summary>Default recordings folder: %USERPROFILE%\Videos\DrishtiRemote\Recordings.</summary>
    public static string DefaultRecordingsDirectory
    {
        get
        {
            var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            if (string.IsNullOrWhiteSpace(videos))
            {
                videos = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Videos");
            }

            return Path.Combine(videos, "DrishtiRemote", "Recordings");
        }
    }
}

public sealed record SessionRecordingMetadata
{
    public int Format { get; init; } = SessionRecordingConstants.FormatVersion;
    public string AppVersion { get; init; } = string.Empty;
    public string HostName { get; init; } = string.Empty;
    public DateTimeOffset StartedUtc { get; init; }
}

public sealed record SessionRecordingFrameInfo(long TimestampMs, int Width, int Height, long Offset, int Length);

public sealed record SessionRecordingSummary(string FilePath, string FileName, string HostName, DateTimeOffset StartedUtc, long SizeBytes);

public sealed record SessionRecordingStopResult
{
    public bool Saved { get; init; }
    public string FilePath { get; init; } = string.Empty;
    public string? ErrorMessage { get; init; }
    public TimeSpan Duration { get; init; }
    public int FrameCount { get; init; }
    public long SizeBytes { get; init; }
}

public enum SessionRecordingWriteStatus
{
    Written,
    LimitReached,
    Failed,
}

public sealed record SessionRecordingWriteResult(SessionRecordingWriteStatus Status, string? ErrorMessage = null)
{
    public static readonly SessionRecordingWriteResult Written = new(SessionRecordingWriteStatus.Written);
}

/// <summary>
/// Writes incoming session JPEG frames to a .drishtirec file with elapsed timestamps.
/// Frames are written to a .part file and atomically renamed after the footer is written.
/// </summary>
public sealed class SessionRecorder : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly object _gate = new();
    private readonly string _tempPath;
    private readonly Stopwatch _stopwatch = new();
    private readonly Func<long> _elapsedMs;
    private FileStream? _stream;
    private BinaryWriter? _writer;
    private long _bytesWritten;
    private long _lastTimestampMs;
    private long _lastFlushMs;
    private int _frameCount;
    private bool _stopped;
    private bool _failed;
    private string? _failure;
    private SessionRecordingStopResult? _stopResult;

    private SessionRecorder(
        string finalPath,
        FileStream stream,
        string hostName,
        string appVersion,
        DateTimeOffset startedUtc,
        Func<long>? elapsedMilliseconds)
    {
        FilePath = finalPath;
        _tempPath = finalPath + SessionRecordingConstants.PartialExtension;
        _stream = stream;
        _writer = new BinaryWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true);
        HostName = hostName;
        AppVersion = appVersion;
        StartedUtc = startedUtc;
        _elapsedMs = elapsedMilliseconds ?? (() => _stopwatch.ElapsedMilliseconds);
        _stopwatch.Start();

        WriteHeader();
    }

    public string FilePath { get; }
    public string HostName { get; }
    public string AppVersion { get; }
    public DateTimeOffset StartedUtc { get; }
    public bool IsRecording => !_stopped && !_failed;

    public int FrameCount
    {
        get
        {
            lock (_gate)
            {
                return _frameCount;
            }
        }
    }

    public TimeSpan Elapsed => TimeSpan.FromMilliseconds(Math.Max(0, _elapsedMs()));

    /// <summary>
    /// Starts writing a new recording. Without <paramref name="filePath"/>, a timestamped unique
    /// session-YYYYMMDD-HHMMSS.drishtirec path is created in the destination folder.
    /// </summary>
    public static SessionRecorder Start(
        string hostName,
        string? destinationDirectory = null,
        string? appVersion = null,
        DateTimeOffset? startedUtc = null,
        Func<long>? elapsedMilliseconds = null,
        string? filePath = null)
    {
        string finalPath;
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            finalPath = Path.GetFullPath(filePath!.Trim());
            var parent = Path.GetDirectoryName(finalPath);
            if (string.IsNullOrEmpty(parent))
            {
                throw new ArgumentException("The recording file path is not valid.", nameof(filePath));
            }

            Directory.CreateDirectory(parent);
            if (File.Exists(finalPath))
            {
                throw new IOException("The recording file already exists.");
            }
        }
        else
        {
            var directory = string.IsNullOrWhiteSpace(destinationDirectory)
                ? SessionRecordingConstants.DefaultRecordingsDirectory
                : destinationDirectory.Trim();
            Directory.CreateDirectory(directory);
            var started = startedUtc ?? DateTimeOffset.UtcNow;
            finalPath = CreateUniqueFilePath(directory, started);
        }

        var startTime = startedUtc ?? DateTimeOffset.UtcNow;
        var tempPath = finalPath + SessionRecordingConstants.PartialExtension;
        FileStream? stream = null;
        try
        {
            stream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.Read,
                256 * 1024,
                FileOptions.SequentialScan);
            return new SessionRecorder(
                finalPath,
                stream,
                (hostName ?? string.Empty).Trim(),
                string.IsNullOrWhiteSpace(appVersion) ? AppInfo.Version : appVersion.Trim(),
                startTime,
                elapsedMilliseconds);
        }
        catch
        {
            stream?.Dispose();
            TryDeleteFile(tempPath);
            throw;
        }
    }

    public static string EnsureExtension(string path) =>
        path.EndsWith(SessionRecordingConstants.FileExtension, StringComparison.OrdinalIgnoreCase)
            ? path
            : path + SessionRecordingConstants.FileExtension;

    public SessionRecordingWriteResult WriteFrame(VideoFramePacket frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        lock (_gate)
        {
            if (_stopped)
            {
                return new SessionRecordingWriteResult(SessionRecordingWriteStatus.Failed, "The recording is not active.");
            }

            if (_failed)
            {
                return new SessionRecordingWriteResult(SessionRecordingWriteStatus.Failed, _failure ?? "The recording failed.");
            }

            if (_writer is null ||
                frame.Data.Length == 0 ||
                frame.Data.Length > SessionRecordingConstants.MaxFrameBytes ||
                frame.Width <= 0 ||
                frame.Height <= 0 ||
                frame.Width > 65535 ||
                frame.Height > 65535)
            {
                return new SessionRecordingWriteResult(SessionRecordingWriteStatus.Failed, "The frame could not be recorded.");
            }

            if (_frameCount >= SessionRecordingConstants.MaxFrames)
            {
                return new SessionRecordingWriteResult(
                    SessionRecordingWriteStatus.LimitReached,
                    "The recording reached its maximum length.");
            }

            var recordBytes = 21L + frame.Data.Length;
            if (_bytesWritten + recordBytes + 24 > SessionRecordingConstants.MaxFileBytes)
            {
                return new SessionRecordingWriteResult(
                    SessionRecordingWriteStatus.LimitReached,
                    "The recording reached its maximum file size.");
            }

            var timestampMs = Math.Max(_lastTimestampMs, Math.Max(0, _elapsedMs()));
            try
            {
                _writer.Write(SessionRecordingConstants.RecordFrame);
                _writer.Write(timestampMs);
                _writer.Write(frame.Width);
                _writer.Write(frame.Height);
                _writer.Write(frame.Data.Length);
                _writer.Write(frame.Data);
                _frameCount++;
                _lastTimestampMs = timestampMs;
                _bytesWritten += recordBytes;
                if (timestampMs - _lastFlushMs >= 2000 || frame.Data.Length >= 512 * 1024)
                {
                    _writer.Flush();
                    _lastFlushMs = timestampMs;
                }

                return SessionRecordingWriteResult.Written;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                _failed = true;
                _failure = "The recording could not be written to disk.";
                return new SessionRecordingWriteResult(SessionRecordingWriteStatus.Failed, _failure);
            }
        }
    }

    /// <summary>Finishes the recording, writes the footer, and renames the .part file to .drishtirec.</summary>
    public SessionRecordingStopResult Stop()
    {
        lock (_gate)
        {
            if (_stopped)
            {
                return _stopResult ?? new SessionRecordingStopResult { ErrorMessage = "The recording is not active." };
            }

            _stopped = true;
            var durationMs = Math.Max(0, _elapsedMs());
            try
            {
                if (_failed)
                {
                    DisposeStreams();
                    TryDeleteFile(_tempPath);
                    _stopResult = new SessionRecordingStopResult
                    {
                        ErrorMessage = _failure ?? "The recording failed.",
                        FrameCount = _frameCount,
                        Duration = TimeSpan.FromMilliseconds(durationMs),
                    };
                    return _stopResult;
                }

                if (_frameCount == 0 || _writer is null)
                {
                    DisposeStreams();
                    TryDeleteFile(_tempPath);
                    _stopResult = new SessionRecordingStopResult
                    {
                        FrameCount = 0,
                        Duration = TimeSpan.FromMilliseconds(durationMs),
                    };
                    return _stopResult;
                }

                _writer.Write(SessionRecordingConstants.RecordFooter);
                _writer.Write(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                _writer.Write(durationMs);
                _writer.Write(_frameCount);
                _writer.Flush();
                DisposeStreams();
                File.Move(_tempPath, FilePath, overwrite: false);
                var size = new FileInfo(FilePath).Length;
                _stopResult = new SessionRecordingStopResult
                {
                    Saved = true,
                    FilePath = FilePath,
                    FrameCount = _frameCount,
                    Duration = TimeSpan.FromMilliseconds(durationMs),
                    SizeBytes = size,
                };
                return _stopResult;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                DisposeStreams();
                TryDeleteFile(_tempPath);
                _stopResult = new SessionRecordingStopResult
                {
                    ErrorMessage = "The recording could not be saved.",
                    FrameCount = _frameCount,
                    Duration = TimeSpan.FromMilliseconds(durationMs),
                };
                return _stopResult;
            }
        }
    }

    public void Dispose() => Stop();

    /// <summary>Builds a collision-free session-YYYYMMDD-HHMMSS.drishtirec path (with -2, -3 suffixes).</summary>
    public static string CreateUniqueFilePath(string directory, DateTimeOffset startedUtc)
    {
        var baseName = "session-" + startedUtc.ToLocalTime().ToString("yyyyMMdd-HHmmss");
        for (var attempt = 1; attempt < 10_000; attempt++)
        {
            var suffix = attempt == 1 ? string.Empty : "-" + attempt.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var candidate = Path.Combine(directory, baseName + suffix + SessionRecordingConstants.FileExtension);
            if (!File.Exists(candidate) && !File.Exists(candidate + SessionRecordingConstants.PartialExtension))
            {
                return candidate;
            }
        }

        return Path.Combine(directory, baseName + "-" + Guid.NewGuid().ToString("N") + SessionRecordingConstants.FileExtension);
    }

    private void WriteHeader()
    {
        var metadata = new SessionRecordingMetadata
        {
            Format = SessionRecordingConstants.FormatVersion,
            AppVersion = AppVersion,
            HostName = HostName,
            StartedUtc = StartedUtc,
        };
        var json = JsonSerializer.SerializeToUtf8Bytes(metadata, JsonOptions);
        if (json.Length > SessionRecordingConstants.MaxMetadataBytes)
        {
            throw new InvalidOperationException("Recording metadata is too large.");
        }

        // Magic (8) + metadata record (1 + 4 + json).
        _writer!.Write(SessionRecordingConstants.Magic);
        _writer.Write(SessionRecordingConstants.RecordMetadata);
        _writer.Write(json.Length);
        _writer.Write(json);
        _bytesWritten = SessionRecordingConstants.Magic.Length + 5 + json.Length;
    }

    private void DisposeStreams()
    {
        try
        {
            _writer?.Dispose();
        }
        catch
        {
            // ignored
        }

        try
        {
            _stream?.Dispose();
        }
        catch
        {
            // ignored
        }

        _writer = null;
        _stream = null;
    }

    private static void TryDeleteFile(string path)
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
            // Best effort cleanup.
        }
    }
}

/// <summary>Reader/validator for .drishtirec files (metadata, frame index, frame payloads).</summary>
public sealed class SessionRecordingFile
{
    private const long MaxAcceptedFileBytes = SessionRecordingConstants.MaxFileBytes + 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private SessionRecordingFile(
        string filePath,
        SessionRecordingMetadata metadata,
        IReadOnlyList<SessionRecordingFrameInfo> frames,
        DateTimeOffset endedUtc,
        long durationMs,
        long sizeBytes)
    {
        FilePath = filePath;
        Metadata = metadata;
        Frames = frames;
        EndedUtc = endedUtc;
        DurationMs = durationMs;
        SizeBytes = sizeBytes;
    }

    public string FilePath { get; }
    public SessionRecordingMetadata Metadata { get; }
    public IReadOnlyList<SessionRecordingFrameInfo> Frames { get; }
    public DateTimeOffset EndedUtc { get; }
    public long DurationMs { get; }
    public long SizeBytes { get; }

    public static SessionRecordingFile Open(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("A recording file path is required.", nameof(filePath));
        }

        var fullPath = Path.GetFullPath(filePath);
        try
        {
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
            if (stream.Length > MaxAcceptedFileBytes)
            {
                throw new InvalidDataException("The recording file is too large.");
            }

            var magic = ReadExact(stream, SessionRecordingConstants.Magic.Length);
            if (!magic.AsSpan().SequenceEqual(SessionRecordingConstants.Magic))
            {
                throw new InvalidDataException("The file is not a Drishti Remote recording.");
            }

            long position = magic.Length;
            var kind = stream.ReadByte();
            if (kind != SessionRecordingConstants.RecordMetadata)
            {
                throw new InvalidDataException("The recording metadata is missing.");
            }

            position++;
            var metadataLength = ReadInt32(stream, ref position);
            if (metadataLength <= 0 || metadataLength > SessionRecordingConstants.MaxMetadataBytes)
            {
                throw new InvalidDataException("The recording metadata is not valid.");
            }

            var metadataBytes = ReadExact(stream, metadataLength);
            position += metadataLength;
            SessionRecordingMetadata? metadata;
            try
            {
                metadata = JsonSerializer.Deserialize<SessionRecordingMetadata>(metadataBytes, JsonOptions);
            }
            catch (JsonException)
            {
                throw new InvalidDataException("The recording metadata is not valid.");
            }

            if (metadata is null || metadata.Format != SessionRecordingConstants.FormatVersion)
            {
                throw new InvalidDataException("This recording was made by an unsupported version.");
            }

            metadata = metadata with
            {
                AppVersion = (metadata.AppVersion ?? string.Empty).Trim(),
                HostName = (metadata.HostName ?? string.Empty).Trim(),
            };

            var frames = new List<SessionRecordingFrameInfo>();
            long lastTimestampMs = 0;
            var fileLength = stream.Length;
            while (true)
            {
                var recordKind = stream.ReadByte();
                if (recordKind < 0)
                {
                    throw new InvalidDataException("The recording is incomplete or damaged (missing footer).");
                }

                position++;
                if (recordKind == SessionRecordingConstants.RecordFooter)
                {
                    var endedUnixMs = ReadInt64(stream, ref position);
                    var durationMs = ReadInt64(stream, ref position);
                    var frameCount = ReadInt32(stream, ref position);
                    if (frameCount != frames.Count || durationMs < 0)
                    {
                        throw new InvalidDataException("The recording footer is not valid.");
                    }

                    DateTimeOffset endedUtc;
                    try
                    {
                        endedUtc = DateTimeOffset.FromUnixTimeMilliseconds(endedUnixMs);
                    }
                    catch (ArgumentOutOfRangeException)
                    {
                        throw new InvalidDataException("The recording footer is not valid.");
                    }

                    if (stream.ReadByte() != -1)
                    {
                        throw new InvalidDataException("The recording contains unexpected trailing data.");
                    }

                    var effectiveDuration = Math.Max(durationMs, frames.Count > 0 ? frames[^1].TimestampMs : 0);
                    return new SessionRecordingFile(fullPath, metadata, frames, endedUtc, effectiveDuration, fileLength);
                }

                if (recordKind != SessionRecordingConstants.RecordFrame)
                {
                    throw new InvalidDataException("The recording contains an unknown record.");
                }

                if (frames.Count >= SessionRecordingConstants.MaxFrames)
                {
                    throw new InvalidDataException("The recording contains too many frames.");
                }

                var timestampMs = ReadInt64(stream, ref position);
                var width = ReadInt32(stream, ref position);
                var height = ReadInt32(stream, ref position);
                var dataLength = ReadInt32(stream, ref position);
                if (timestampMs < 0 ||
                    timestampMs < lastTimestampMs ||
                    width <= 0 ||
                    height <= 0 ||
                    width > 65535 ||
                    height > 65535 ||
                    dataLength <= 0 ||
                    dataLength > SessionRecordingConstants.MaxFrameBytes)
                {
                    throw new InvalidDataException("The recording contains an invalid frame header.");
                }

                var offset = position;
                if (offset + dataLength > fileLength)
                {
                    throw new InvalidDataException("The recording is incomplete or damaged.");
                }

                frames.Add(new SessionRecordingFrameInfo(timestampMs, width, height, offset, dataLength));
                lastTimestampMs = timestampMs;
                stream.Seek(offset + dataLength, SeekOrigin.Begin);
                position += dataLength;
            }
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (EndOfStreamException)
        {
            throw new InvalidDataException("The recording is incomplete or damaged.");
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The recording metadata is not valid.");
        }
    }

    /// <summary>Reads only the header metadata and file size for fast listings.</summary>
    public static bool TryReadSummary(string filePath, out SessionRecordingSummary? summary)
    {
        summary = null;
        try
        {
            var fullPath = Path.GetFullPath(filePath);
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096);
            if (stream.Length < SessionRecordingConstants.Magic.Length + 5)
            {
                return false;
            }

            var magic = ReadExact(stream, SessionRecordingConstants.Magic.Length);
            if (!magic.AsSpan().SequenceEqual(SessionRecordingConstants.Magic))
            {
                return false;
            }

            var kind = stream.ReadByte();
            if (kind != SessionRecordingConstants.RecordMetadata)
            {
                return false;
            }

            var lengthBytes = ReadExact(stream, sizeof(int));
            var metadataLength = BinaryPrimitives.ReadInt32LittleEndian(lengthBytes);
            if (metadataLength <= 0 || metadataLength > SessionRecordingConstants.MaxMetadataBytes)
            {
                return false;
            }

            var metadata = JsonSerializer.Deserialize<SessionRecordingMetadata>(ReadExact(stream, metadataLength), JsonOptions);
            if (metadata is null || metadata.Format != SessionRecordingConstants.FormatVersion)
            {
                return false;
            }

            summary = new SessionRecordingSummary(
                fullPath,
                Path.GetFileName(fullPath),
                (metadata.HostName ?? string.Empty).Trim(),
                metadata.StartedUtc,
                stream.Length);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public byte[] ReadFrameData(int index)
    {
        if (index < 0 || index >= Frames.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        var frame = Frames[index];
        using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
        stream.Seek(frame.Offset, SeekOrigin.Begin);
        return ReadExact(stream, frame.Length);
    }

    private static byte[] ReadExact(Stream stream, int length)
    {
        var buffer = new byte[length];
        stream.ReadExactly(buffer);
        return buffer;
    }

    private static int ReadInt32(Stream stream, ref long position)
    {
        var bytes = ReadExact(stream, sizeof(int));
        position += sizeof(int);
        return BinaryPrimitives.ReadInt32LittleEndian(bytes);
    }

    private static long ReadInt64(Stream stream, ref long position)
    {
        var bytes = ReadExact(stream, sizeof(long));
        position += sizeof(long);
        return BinaryPrimitives.ReadInt64LittleEndian(bytes);
    }
}
