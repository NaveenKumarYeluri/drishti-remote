using System.Globalization;
using System.Text;

namespace DrishtiRemote.App.Services;

/// <summary>Display metadata for one retained rotating log file.</summary>
public sealed record LogFileEntry(string Path, string FileName, long SizeBytes, DateTimeOffset LastWriteUtc);

/// <summary>
/// A small, privacy-conscious rolling text log. Each line is a single timestamped UTF-8 entry;
/// control characters are flattened so callers cannot inject extra lines. When the active file
/// reaches <paramref name="maxFileBytes"/> it rolls to <c>drishti.1.log</c> and older files shift
/// up, keeping only <paramref name="maxFiles"/> files in total. Failures are swallowed so logging
/// never interrupts the app.
/// </summary>
public sealed class RotatingLogWriter
{
    public const long DefaultMaxFileBytes = 512 * 1024;
    public const int DefaultMaxFiles = 5;
    public const string ActiveFileName = "drishti.log";

    private const int MaxCategoryLength = 32;
    private const int MaxMessageLength = 2000;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly object _gate = new();
    private readonly long _maxFileBytes;
    private readonly int _maxFiles;

    public RotatingLogWriter(
        string directory,
        long maxFileBytes = DefaultMaxFileBytes,
        int maxFiles = DefaultMaxFiles)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new ArgumentException("A log directory is required.", nameof(directory));
        }

        if (maxFileBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxFileBytes), "The log size limit must be positive.");
        }

        if (maxFiles <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxFiles), "At least one log file must be kept.");
        }

        Directory = Path.GetFullPath(directory);
        _maxFileBytes = maxFileBytes;
        _maxFiles = maxFiles;
    }

    public string Directory { get; }

    public string ActiveLogPath => Path.Combine(Directory, ActiveFileName);

    public void Info(string category, string message) => Write("INFO", category, message);

    public void Warn(string category, string message) => Write("WARN", category, message);

    public void Error(string category, string message, Exception? exception = null) =>
        Write("ERROR", category, message, exception);

    public void Write(string level, string category, string message, Exception? exception = null)
    {
        var normalizedLevel = string.IsNullOrWhiteSpace(level) ? "INFO" : level.Trim().ToUpperInvariant();
        if (normalizedLevel.Length > 5)
        {
            normalizedLevel = normalizedLevel[..5];
        }

        var line = FormatLine(DateTimeOffset.UtcNow, normalizedLevel, category, message, exception);
        var lineBytes = Utf8NoBom.GetByteCount(line) + Environment.NewLine.Length;

        lock (_gate)
        {
            try
            {
                System.IO.Directory.CreateDirectory(Directory);
                RollIfNeeded(lineBytes);
                File.AppendAllText(ActiveLogPath, line + Environment.NewLine, Utf8NoBom);
            }
            catch
            {
                // Logging must never break a session or the UI.
            }
        }
    }

    /// <summary>Existing log files ordered from oldest to newest (rotated files first, active last).</summary>
    public IReadOnlyList<string> GetLogFiles()
    {
        lock (_gate)
        {
            return GetLogFilesUnderLock();
        }
    }

    /// <summary>Retained log files with size and last-write metadata, sorted newest first.</summary>
    public IReadOnlyList<LogFileEntry> GetLogFileEntries()
    {
        lock (_gate)
        {
            var entries = new List<LogFileEntry>();
            foreach (var path in GetLogFilesUnderLock())
            {
                try
                {
                    var info = new FileInfo(path);
                    if (info.Exists)
                    {
                        entries.Add(new LogFileEntry(
                            info.FullName,
                            info.Name,
                            info.Length,
                            new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero)));
                    }
                }
                catch
                {
                    // The file may have just rolled away; skip it.
                }
            }

            entries.Sort((left, right) => right.LastWriteUtc.CompareTo(left.LastWriteUtc));
            return entries;
        }
    }

    /// <summary>Deletes every retained log file. Returns the number of files removed.</summary>
    public int DeleteAllLogs()
    {
        lock (_gate)
        {
            var removed = 0;
            foreach (var path in GetLogFilesUnderLock())
            {
                try
                {
                    File.Delete(path);
                    removed++;
                }
                catch
                {
                    // Best effort; the file may be locked by another reader.
                }
            }

            return removed;
        }
    }

    /// <summary>
    /// Deletes rotated files older than <paramref name="days"/> and trims older lines from the
    /// active log. Returns the number of files removed or trimmed.
    /// </summary>
    public int DeleteLogsOlderThan(int days, DateTimeOffset? nowUtc = null)
    {
        if (days <= 0)
        {
            return 0;
        }

        var cutoff = (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime().AddDays(-days);
        lock (_gate)
        {
            var changed = 0;
            foreach (var path in GetLogFilesUnderLock())
            {
                try
                {
                    if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(ActiveLogPath), StringComparison.OrdinalIgnoreCase))
                    {
                        var lines = ReadAllLinesShared(path);
                        var kept = new List<string>(lines.Length);
                        var removedLines = 0;
                        foreach (var line in lines)
                        {
                            if (TryParseLineTimestampUtc(line, out var timestamp) && timestamp < cutoff)
                            {
                                removedLines++;
                            }
                            else
                            {
                                kept.Add(line);
                            }
                        }

                        if (removedLines > 0)
                        {
                            changed++;
                            if (kept.Count == 0)
                            {
                                File.Delete(path);
                            }
                            else
                            {
                                File.WriteAllText(path, string.Join(Environment.NewLine, kept) + Environment.NewLine, Utf8NoBom);
                            }
                        }
                    }
                    else if (File.GetLastWriteTimeUtc(path) < cutoff.UtcDateTime)
                    {
                        File.Delete(path);
                        changed++;
                    }
                }
                catch
                {
                    // Best effort; skip files that cannot be removed or rewritten right now.
                }
            }

            return changed;
        }
    }

    /// <summary>
    /// Keeps the newest <paramref name="keepFiles"/> log files (including the active log) and
    /// deletes older rotated files. Returns the number of files removed.
    /// </summary>
    public int KeepLatestLogs(int keepFiles)
    {
        var keep = Math.Clamp(keepFiles, 1, _maxFiles);
        if (keep >= _maxFiles)
        {
            return 0;
        }

        lock (_gate)
        {
            var removed = 0;
            for (var index = keep; index < _maxFiles; index++)
            {
                var path = RotatedPath(index);
                try
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                        removed++;
                    }
                }
                catch
                {
                    // Best effort.
                }
            }

            return removed;
        }
    }

    private static string[] ReadAllLinesShared(string path)
    {
        try
        {
            return File.ReadAllLines(path, Encoding.UTF8);
        }
        catch
        {
            return [];
        }
    }

    private static bool TryParseLineTimestampUtc(string line, out DateTimeOffset timestampUtc)
    {
        timestampUtc = default;
        if (line.Length < 26 || line[0] != '[' || line[25] != ']')
        {
            return false;
        }

        return DateTimeOffset.TryParseExact(
            line.AsSpan(1, 24),
            "yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out timestampUtc);
    }

    /// <summary>Builds a single text report containing all retained log files.</summary>
    public string BuildReport(DateTimeOffset? exportedAtUtc = null, string? appVersion = null)
    {
        lock (_gate)
        {
            var files = GetLogFilesUnderLock();
            var builder = new StringBuilder();
            builder.AppendLine("Drishti Remote logs");
            builder.AppendLine("Exported: " + (exportedAtUtc ?? DateTimeOffset.UtcNow).UtcDateTime.ToString(
                "yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture));
            if (!string.IsNullOrWhiteSpace(appVersion))
            {
                builder.AppendLine("App version: " + Clean(appVersion, 64));
            }

            builder.AppendLine("Files: " + files.Count.ToString(CultureInfo.InvariantCulture));

            if (files.Count == 0)
            {
                builder.AppendLine();
                builder.AppendLine("(no log entries yet)");
                return builder.ToString().TrimEnd();
            }

            foreach (var file in files)
            {
                builder.AppendLine();
                builder.AppendLine("----- " + Path.GetFileName(file) + " -----");
                var content = ReadShared(file);
                builder.Append(content.TrimEnd());
                builder.AppendLine();
            }

            return builder.ToString().TrimEnd();
        }
    }

    /// <summary>Writes <see cref="BuildReport"/> to an arbitrary destination file chosen by the user.</summary>
    public void Export(string destinationPath, string? appVersion = null)
    {
        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            throw new ArgumentException("An export path is required.", nameof(destinationPath));
        }

        var fullPath = Path.GetFullPath(destinationPath);
        var report = BuildReport(appVersion: appVersion);
        var parent = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parent))
        {
            System.IO.Directory.CreateDirectory(parent);
        }

        File.WriteAllText(fullPath, report + Environment.NewLine, Utf8NoBom);
    }

    private static string FormatLine(
        DateTimeOffset timestampUtc,
        string level,
        string category,
        string message,
        Exception? exception)
    {
        var builder = new StringBuilder();
        builder.Append('[');
        builder.Append(timestampUtc.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
        builder.Append("] [");
        builder.Append(level.PadRight(5));
        builder.Append("] [");
        builder.Append(Clean(string.IsNullOrWhiteSpace(category) ? "App" : category, MaxCategoryLength));
        builder.Append("] ");
        builder.Append(Clean(message, MaxMessageLength));

        if (exception is not null)
        {
            builder.Append(" | ");
            builder.Append(exception.GetType().Name);
            var detail = Clean(exception.Message, 500);
            if (detail.Length > 0)
            {
                builder.Append(": ");
                builder.Append(detail);
            }
        }

        return builder.ToString();
    }

    private static string Clean(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(Math.Min(text.Length, maxLength));
        foreach (var ch in text)
        {
            if (builder.Length >= maxLength)
            {
                break;
            }

            builder.Append(char.IsControl(ch) ? ' ' : ch);
        }

        return builder.ToString().Trim();
    }

    private void RollIfNeeded(int nextLineBytes)
    {
        var active = new FileInfo(ActiveLogPath);
        if (!active.Exists || active.Length == 0 || active.Length + nextLineBytes <= _maxFileBytes)
        {
            return;
        }

        if (_maxFiles == 1)
        {
            File.Delete(ActiveLogPath);
            return;
        }

        var oldest = RotatedPath(_maxFiles - 1);
        if (File.Exists(oldest))
        {
            File.Delete(oldest);
        }

        for (var index = _maxFiles - 2; index >= 1; index--)
        {
            var source = RotatedPath(index);
            if (File.Exists(source))
            {
                File.Move(source, RotatedPath(index + 1), overwrite: true);
            }
        }

        File.Move(ActiveLogPath, RotatedPath(1), overwrite: true);
    }

    private List<string> GetLogFilesUnderLock()
    {
        var files = new List<string>(_maxFiles);
        for (var index = _maxFiles - 1; index >= 1; index--)
        {
            var path = RotatedPath(index);
            if (File.Exists(path))
            {
                files.Add(path);
            }
        }

        if (File.Exists(ActiveLogPath))
        {
            files.Add(ActiveLogPath);
        }

        return files;
    }

    private string RotatedPath(int index) => Path.Combine(Directory, $"drishti.{index}.log");

    private static string ReadShared(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
        catch
        {
            return "(could not read this log file)";
        }
    }
}
