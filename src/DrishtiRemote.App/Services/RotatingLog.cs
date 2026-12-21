using System.Globalization;
using System.Text;

namespace DrishtiRemote.App.Services;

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
