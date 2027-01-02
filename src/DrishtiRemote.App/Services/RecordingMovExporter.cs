using System.Buffers.Binary;
using System.Text;
using SkiaSharp;

namespace DrishtiRemote.App.Services;

/// <summary>Optional re-encoding settings for recording exports. maxDimension 0 copies frames unchanged.</summary>
public sealed record RecordingExportOptions
{
    public int MaxDimension { get; init; }
    public int JpegQuality { get; init; } = 85;

    public bool Reencode => MaxDimension > 0;
}

/// <summary>
/// Exports a <c>.drishtirec</c> session recording to a QuickTime MOV (Motion JPEG) file with
/// variable frame timing. Each frame keeps its original timestamp spacing through the sample
/// duration table, unlike constant-rate AVI. When <see cref="RecordingExportOptions.MaxDimension"/>
/// is set, JPEG frames are decoded, scaled to fit that longest side (even dimensions) and
/// re-encoded at <see cref="RecordingExportOptions.JpegQuality"/>. Audio is never included.
/// </summary>
public static class RecordingMovExporter
{
    public const string FileExtension = ".mov";
    private const int DefaultFrameDurationMs = 40;
    private const uint Timescale = 1000;

    public static string EnsureExtension(string path) =>
        path.EndsWith(FileExtension, StringComparison.OrdinalIgnoreCase) ? path : path + FileExtension;

    public static RecordingExportResult ExportFile(
        string recordingPath,
        string outputPath,
        RecordingExportOptions? options = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var recording = SessionRecordingFile.Open(recordingPath);
            return Export(recording, outputPath, options, progress, cancellationToken);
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
        RecordingExportOptions? options = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(recording);
        options ??= new RecordingExportOptions();
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            return RecordingExportResult.Fail("Choose an output file.");
        }

        var frames = recording.Frames;
        if (frames.Count == 0)
        {
            return RecordingExportResult.Fail("This recording has no frames to export.");
        }

        if (options.JpegQuality is < 1 or > 100)
        {
            return RecordingExportResult.Fail("Choose a JPEG quality between 1 and 100.");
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
            {
                WriteMov(recording, options, stream, progress, cancellationToken);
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
        catch (Exception ex)
        {
            TryDelete(tempPath);
            return RecordingExportResult.Fail($"Could not export the recording: {ex.Message}", fullPath);
        }
    }

    public static (int Width, int Height) TargetDimensions(int width, int height, RecordingExportOptions options)
    {
        if (width <= 0 || height <= 0)
        {
            throw new InvalidDataException("A recording frame has invalid dimensions.");
        }

        if (!options.Reencode)
        {
            return (width, height);
        }

        var longest = Math.Max(width, height);
        var scale = longest > options.MaxDimension ? options.MaxDimension / (double)longest : 1.0;
        var scaledWidth = MakeEven(Math.Max(2, (int)Math.Round(width * scale)));
        var scaledHeight = MakeEven(Math.Max(2, (int)Math.Round(height * scale)));
        return (scaledWidth, scaledHeight);
    }

    private static int MakeEven(int value) => value & ~1;

    private const long MaxDecodePixels = 16_000_000;

    private static byte[] ReencodeFrame(byte[] data, int targetWidth, int targetHeight, int quality)
    {
        using (var codec = SKCodec.Create(new MemoryStream(data, writable: false)))
        {
            if (codec is null ||
                codec.Info.Width <= 0 ||
                codec.Info.Height <= 0 ||
                (long)codec.Info.Width * codec.Info.Height > MaxDecodePixels)
            {
                throw new InvalidDataException("A recording frame has invalid or oversized dimensions.");
            }
        }

        using var source = SKBitmap.Decode(data)
            ?? throw new InvalidDataException("A recording frame is not a valid JPEG image.");
        using var target = new SKBitmap(new SKImageInfo(targetWidth, targetHeight, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        using (var canvas = new SKCanvas(target))
        {
            canvas.Clear(SKColors.Black);
            canvas.DrawBitmap(
                source,
                new SKRect(0, 0, targetWidth, targetHeight),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        }

        using var image = SKImage.FromBitmap(target);
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, quality);
        if (encoded is null || encoded.Size == 0)
        {
            throw new InvalidDataException("Could not encode a recording frame.");
        }

        return encoded.ToArray();
    }

    private static void WriteMov(
        SessionRecordingFile recording,
        RecordingExportOptions options,
        FileStream stream,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var frames = recording.Frames;
        var first = frames[0];
        var (width, height) = TargetDimensions(first.Width, first.Height, options);
        if (width > ushort.MaxValue || height > ushort.MaxValue)
        {
            throw new InvalidDataException("The recording dimensions are too large for MOV export.");
        }

        var durationsMs = ComputeSampleDurationsMs(frames, recording.DurationMs);
        long totalDuration = 0;
        foreach (var duration in durationsMs)
        {
            totalDuration += duration;
        }

        var movieDuration = (uint)Math.Clamp(totalDuration, 1, uint.MaxValue);

        // ftyp box: QuickTime movie brand with isom compatibility.
        var ftyp = BuildBox("ftyp", w =>
        {
            w.WriteFourCc("qt  ");
            w.WriteUInt32(0);
            w.WriteFourCc("qt  ");
            w.WriteFourCc("isom");
        });
        stream.Write(ftyp, 0, ftyp.Length);

        var mdatSizePosition = stream.Position;
        WriteUInt32(stream, 0);
        WriteFourCc(stream, "mdat");
        var sampleDataOffset = stream.Position;
        var sizes = new List<uint>(frames.Count);
        for (var i = 0; i < frames.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var data = recording.ReadFrameData(i);
            if (data.Length == 0 || data.Length > SessionRecordingConstants.MaxFrameBytes)
            {
                throw new InvalidDataException("A recording frame is not valid.");
            }

            if (options.Reencode)
            {
                data = ReencodeFrame(data, width, height, options.JpegQuality);
            }

            stream.Write(data, 0, data.Length);
            sizes.Add((uint)data.Length);
            progress?.Report((i + 1) * 100.0 / frames.Count);
        }

        PatchUInt32(stream, mdatSizePosition, (uint)(stream.Position - mdatSizePosition));

        var moov = BuildOptionalBox("moov", w =>
        {
            w.WriteBox("mvhd", m =>
            {
                m.WriteUInt32(0); // version + flags
                m.WriteUInt32(0); // creation time
                m.WriteUInt32(0); // modification time
                m.WriteUInt32(Timescale);
                m.WriteUInt32(movieDuration);
                m.WriteUInt32(0x00010000); // rate 1.0
                m.WriteUInt16(0x0100); // volume 1.0
                m.WriteUInt16(0);
                m.WriteUInt32(0);
                m.WriteUInt32(0);
                WriteMatrix(m);
                for (var i = 0; i < 6; i++)
                {
                    m.WriteUInt32(0);
                }

                m.WriteUInt32(2); // next track id
            });

            w.WriteBox("trak", t =>
            {
                t.WriteBox("tkhd", k =>
                {
                    k.WriteUInt32(0x00000007); // enabled | in movie | in preview
                    k.WriteUInt32(0);
                    k.WriteUInt32(0);
                    k.WriteUInt32(1); // track id
                    k.WriteUInt32(0);
                    k.WriteUInt32(movieDuration);
                    k.WriteUInt32(0);
                    k.WriteUInt32(0);
                    k.WriteUInt16(0); // layer
                    k.WriteUInt16(0); // alternate group
                    k.WriteUInt16(0); // volume
                    k.WriteUInt16(0);
                    WriteMatrix(k);
                    k.WriteUInt32((uint)width << 16);
                    k.WriteUInt32((uint)height << 16);
                });

                t.WriteBox("mdia", m =>
                {
                    m.WriteBox("mdhd", h =>
                    {
                        h.WriteUInt32(0);
                        h.WriteUInt32(0);
                        h.WriteUInt32(0);
                        h.WriteUInt32(Timescale);
                        h.WriteUInt32(movieDuration);
                        h.WriteUInt16(0x55C4); // 'und'
                        h.WriteUInt16(0);
                    });

                    m.WriteBox("hdlr", h =>
                    {
                        h.WriteUInt32(0);
                        h.WriteUInt32(0);
                        h.WriteFourCc("vide");
                        h.WriteUInt32(0);
                        h.WriteUInt32(0);
                        h.WriteUInt32(0);
                        h.WriteBytes(Encoding.ASCII.GetBytes("VideoHandler\0"));
                    });

                    m.WriteBox("minf", n =>
                    {
                        n.WriteBox("vmhd", v =>
                        {
                            v.WriteUInt32(1); // version 0 + flags 1
                            v.WriteUInt16(0); // graphics mode
                            v.WriteUInt16(0);
                            v.WriteUInt16(0);
                            v.WriteUInt16(0);
                        });

                        n.WriteBox("dinf", d =>
                        {
                            d.WriteBox("dref", r =>
                            {
                                r.WriteUInt32(0);
                                r.WriteUInt32(1);
                                r.WriteBox("url ", u => u.WriteUInt32(1)); // self-contained
                            });
                        });

                        n.WriteBox("stbl", b =>
                        {
                            b.WriteBox("stsd", s =>
                            {
                                s.WriteUInt32(0);
                                s.WriteUInt32(1);
                                s.WriteBox("jpeg", e =>
                                {
                                    e.WriteZero(6);
                                    e.WriteUInt16(1); // data reference index
                                    e.WriteUInt16(0); // version
                                    e.WriteUInt16(0); // revision
                                    e.WriteUInt32(0); // vendor
                                    e.WriteUInt32(0); // temporal quality
                                    e.WriteUInt32(0); // spatial quality
                                    e.WriteUInt16((ushort)width);
                                    e.WriteUInt16((ushort)height);
                                    e.WriteUInt32(0x00480000); // 72 dpi
                                    e.WriteUInt32(0x00480000);
                                    e.WriteUInt32(0); // data size
                                    e.WriteUInt16(1); // frame count
                                    var name = Encoding.ASCII.GetBytes("Drishti Remote");
                                    e.WriteByte((byte)name.Length);
                                    e.WriteBytes(name);
                                    e.WriteZero(31 - name.Length);
                                    e.WriteUInt16(24); // depth
                                    e.WriteUInt16(0xFFFF); // color table id -1
                                });
                            });

                            b.WriteBox("stts", s =>
                            {
                                var runs = new List<(uint Count, uint Delta)>();
                                foreach (var duration in durationsMs)
                                {
                                    var delta = (uint)Math.Max(1, duration);
                                    if (runs.Count > 0 && runs[^1].Delta == delta)
                                    {
                                        runs[^1] = (runs[^1].Count + 1, delta);
                                    }
                                    else
                                    {
                                        runs.Add((1, delta));
                                    }
                                }

                                s.WriteUInt32(0);
                                s.WriteUInt32((uint)runs.Count);
                                foreach (var run in runs)
                                {
                                    s.WriteUInt32(run.Count);
                                    s.WriteUInt32(run.Delta);
                                }
                            });

                            b.WriteBox("stsc", s =>
                            {
                                s.WriteUInt32(0);
                                s.WriteUInt32(1);
                                s.WriteUInt32(1);
                                s.WriteUInt32((uint)frames.Count);
                                s.WriteUInt32(1);
                            });

                            b.WriteBox("stsz", s =>
                            {
                                s.WriteUInt32(0);
                                s.WriteUInt32(0);
                                s.WriteUInt32((uint)sizes.Count);
                                foreach (var size in sizes)
                                {
                                    s.WriteUInt32(size);
                                }
                            });

                            b.WriteBox("stco", s =>
                            {
                                s.WriteUInt32(0);
                                s.WriteUInt32(1);
                                s.WriteUInt32((uint)sampleDataOffset);
                            });
                        });
                    });
                });
            });
        });
        stream.Write(moov, 0, moov.Length);
        stream.Flush();
    }

    private static int[] ComputeSampleDurationsMs(IReadOnlyList<SessionRecordingFrameInfo> frames, long durationMs)
    {
        var count = frames.Count;
        var durations = new int[count];
        for (var i = 0; i < count; i++)
        {
            long delta;
            if (count == 1)
            {
                delta = Math.Max(1, durationMs);
            }
            else if (i < count - 1)
            {
                delta = frames[i + 1].TimestampMs - frames[i].TimestampMs;
            }
            else
            {
                delta = Math.Max(1, durationMs - frames[i].TimestampMs);
            }

            if (delta <= 0)
            {
                delta = i > 0 ? durations[i - 1] : DefaultFrameDurationMs;
            }

            if (delta > int.MaxValue)
            {
                delta = int.MaxValue;
            }

            durations[i] = (int)Math.Max(1, delta);
        }

        return durations;
    }

    private static void WriteMatrix(BoxWriter writer)
    {
        writer.WriteUInt32(0x00010000);
        writer.WriteUInt32(0);
        writer.WriteUInt32(0);
        writer.WriteUInt32(0);
        writer.WriteUInt32(0x00010000);
        writer.WriteUInt32(0);
        writer.WriteUInt32(0);
        writer.WriteUInt32(0);
        writer.WriteUInt32(0x40000000);
    }

    private static byte[] BuildBox(string type, Action<BoxWriter> body)
    {
        var writer = new BoxWriter();
        writer.WriteBox(type, body);
        return writer.ToArray();
    }

    private static byte[] BuildOptionalBox(string type, Action<BoxWriter> body)
    {
        var writer = new BoxWriter();
        writer.WriteBox(type, body);
        return writer.ToArray();
    }

    private sealed class BoxWriter
    {
        private readonly MemoryStream _stream = new();

        public void WriteBox(string type, Action<BoxWriter> body)
        {
            var child = new BoxWriter();
            body(child);
            var payload = child.ToArray();
            WriteUInt32((uint)(8 + payload.Length));
            WriteFourCc(type);
            WriteBytes(payload);
        }

        public void WriteBytes(byte[] bytes) => _stream.Write(bytes, 0, bytes.Length);

        public void WriteByte(byte value) => _stream.WriteByte(value);

        public void WriteZero(int count)
        {
            for (var i = 0; i < count; i++)
            {
                _stream.WriteByte(0);
            }
        }

        public void WriteUInt16(ushort value)
        {
            Span<byte> buffer = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(buffer, value);
            _stream.Write(buffer);
        }

        public void WriteInt16(short value)
        {
            Span<byte> buffer = stackalloc byte[2];
            BinaryPrimitives.WriteInt16BigEndian(buffer, value);
            _stream.Write(buffer);
        }

        public void WriteUInt32(uint value)
        {
            Span<byte> buffer = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(buffer, value);
            _stream.Write(buffer);
        }

        public void WriteInt32(int value)
        {
            Span<byte> buffer = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(buffer, value);
            _stream.Write(buffer);
        }

        public void WriteFourCc(string value)
        {
            if (value.Length != 4)
            {
                throw new ArgumentException("A FourCC must have four characters.", nameof(value));
            }

            WriteBytes(Encoding.ASCII.GetBytes(value));
        }

        public byte[] ToArray() => _stream.ToArray();
    }

    private static void WriteUInt32(Stream stream, uint value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buffer, value);
        stream.Write(buffer);
    }

    private static void WriteFourCc(Stream stream, string value)
    {
        if (value.Length != 4)
        {
            throw new ArgumentException("A FourCC must have four characters.", nameof(value));
        }

        stream.Write(Encoding.ASCII.GetBytes(value));
    }

    private static void PatchUInt32(Stream stream, long position, uint value)
    {
        var end = stream.Position;
        stream.Position = position;
        WriteUInt32(stream, value);
        stream.Position = end;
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
