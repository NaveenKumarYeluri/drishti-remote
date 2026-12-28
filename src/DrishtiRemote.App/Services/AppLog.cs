namespace DrishtiRemote.App.Services;

/// <summary>
/// App-wide rotating log facade. Call <see cref="Initialize"/> once at startup; before that all
/// writes are no-ops, which keeps unit tests and early startup from touching the user's folders.
/// Log only operational metadata: never passwords, one-time codes, SRP material, clipboard text,
/// screen contents, or other session secrets.
/// </summary>
public static class AppLog
{
    private static RotatingLogWriter? _writer;

    /// <summary>Default log folder: %APPDATA%\DrishtiRemote\logs.</summary>
    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "DrishtiRemote",
        "logs");

    public static bool IsEnabled => Volatile.Read(ref _writer) is not null;

    public static string LogDirectory =>
        Volatile.Read(ref _writer)?.Directory ?? DefaultDirectory;

    public static string ActiveLogPath =>
        Volatile.Read(ref _writer)?.ActiveLogPath ?? Path.Combine(DefaultDirectory, RotatingLogWriter.ActiveFileName);

    public static void Initialize(
        string? directory = null,
        long maxFileBytes = RotatingLogWriter.DefaultMaxFileBytes,
        int maxFiles = RotatingLogWriter.DefaultMaxFiles)
    {
        var target = string.IsNullOrWhiteSpace(directory) ? DefaultDirectory : directory;
        var writer = new RotatingLogWriter(target, maxFileBytes, maxFiles);
        try
        {
            Directory.CreateDirectory(writer.Directory);
        }
        catch
        {
            // The writer retries when writing; logging must not block startup.
        }

        Volatile.Write(ref _writer, writer);
    }

    public static void Shutdown() => Volatile.Write(ref _writer, null);

    public static string EnsureLogDirectory()
    {
        var directory = LogDirectory;
        Directory.CreateDirectory(directory);
        return directory;
    }

    public static void Info(string category, string message) =>
        Volatile.Read(ref _writer)?.Info(category, message);

    public static void Warn(string category, string message) =>
        Volatile.Read(ref _writer)?.Warn(category, message);

    public static void Error(string category, string message, Exception? exception = null) =>
        Volatile.Read(ref _writer)?.Error(category, message, exception);

    public static string BuildReport() =>
        Volatile.Read(ref _writer)?.BuildReport(appVersion: AppInfo.Version)
        ?? $"Drishti Remote logs{Environment.NewLine}Logging is not initialized.{Environment.NewLine}";

    public static void Export(string destinationPath)
    {
        var writer = Volatile.Read(ref _writer)
            ?? throw new InvalidOperationException("Logging is not initialized.");
        writer.Export(destinationPath, AppInfo.Version);
    }

    public static IReadOnlyList<LogFileEntry> GetLogFiles() =>
        CurrentWriter().GetLogFileEntries();

    public static int DeleteAllLogs() => CurrentWriter().DeleteAllLogs();

    public static int DeleteLogsOlderThan(int days) => CurrentWriter().DeleteLogsOlderThan(days);

    public static int KeepLatestLogs(int keepFiles) => CurrentWriter().KeepLatestLogs(keepFiles);

    private static RotatingLogWriter CurrentWriter() =>
        Volatile.Read(ref _writer) ?? new RotatingLogWriter(LogDirectory);
}
