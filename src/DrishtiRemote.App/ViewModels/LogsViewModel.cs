using System.Collections.ObjectModel;
using System.Globalization;
using DrishtiRemote.App.Services;

namespace DrishtiRemote.App.ViewModels;

public sealed class LogFileRow
{
    public required string FilePath { get; init; }
    public required string FileName { get; init; }
    public long SizeBytes { get; init; }
    public DateTimeOffset LastWriteUtc { get; init; }

    public string SizeText => SessionDiagnostics.FormatBytes(SizeBytes);
    public string ModifiedText => LastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    public string DetailText => $"{SizeText} \u00B7 {ModifiedText}";
}

/// <summary>Lists retained rotating log files and supports deleting logs by age, count, or all.</summary>
public sealed class LogsViewModel : ObservableObject
{
    private string _statusMessage = string.Empty;
    private bool _isStatusSuccess;
    private bool _isStatusError;
    private int _deleteDays = 7;
    private int _keepFiles = 5;

    public LogsViewModel()
    {
        RefreshCommand = new RelayCommand(Refresh);
        DeleteOlderCommand = new RelayCommand(() => _ = DeleteOlder());
        KeepLatestCommand = new RelayCommand(() => _ = KeepLatest());
        DeleteAllCommand = new RelayCommand(() => _ = DeleteAll());
        DeleteFileCommand = new RelayCommand(parameter =>
        {
            if (parameter is string path)
            {
                DeleteFile(path);
            }
        });
        Refresh();
    }

    public string DirectoryPath => AppLog.LogDirectory;
    public ObservableCollection<LogFileRow> Files { get; } = [];

    public RelayCommand RefreshCommand { get; }
    public RelayCommand DeleteOlderCommand { get; }
    public RelayCommand KeepLatestCommand { get; }
    public RelayCommand DeleteAllCommand { get; }
    public RelayCommand DeleteFileCommand { get; }

    public bool HasFiles => Files.Count > 0;
    public bool IsEmpty => Files.Count == 0;

    public int DeleteDays
    {
        get => _deleteDays;
        set => SetProperty(ref _deleteDays, Math.Clamp(value, 1, 365));
    }

    public int KeepFiles
    {
        get => _keepFiles;
        set => SetProperty(ref _keepFiles, Math.Clamp(value, 1, 5));
    }

    public string SummaryText => Files.Count == 0
        ? "No log files yet."
        : $"{Files.Count} log file{(Files.Count == 1 ? string.Empty : "s")} ({SessionDiagnostics.FormatBytes(Files.Sum(f => f.SizeBytes))}).";

    public string StatusMessage
    {
        get => _statusMessage;
        private set
        {
            if (SetProperty(ref _statusMessage, value))
            {
                OnPropertyChanged(nameof(HasStatus));
            }
        }
    }

    public bool HasStatus => !string.IsNullOrEmpty(_statusMessage);

    public bool IsStatusSuccess
    {
        get => _isStatusSuccess;
        private set => SetProperty(ref _isStatusSuccess, value);
    }

    public bool IsStatusError
    {
        get => _isStatusError;
        private set => SetProperty(ref _isStatusError, value);
    }

    public void Refresh()
    {
        Files.Clear();
        try
        {
            foreach (var entry in AppLog.GetLogFiles())
            {
                Files.Add(new LogFileRow
                {
                    FilePath = entry.Path,
                    FileName = entry.FileName,
                    SizeBytes = entry.SizeBytes,
                    LastWriteUtc = entry.LastWriteUtc,
                });
            }

            ClearStatus();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            SetError("Could not read the logs folder.");
        }

        OnPropertyChanged(nameof(HasFiles));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(SummaryText));
    }

    public bool DeleteOlder()
    {
        try
        {
            var changed = AppLog.DeleteLogsOlderThan(DeleteDays);
            Refresh();
            if (!IsStatusError)
            {
                SetStatus(
                    changed == 0
                        ? $"No logs older than {DeleteDays} day{(DeleteDays == 1 ? string.Empty : "s")} were found."
                        : $"Deleted or trimmed logs older than {DeleteDays} day{(DeleteDays == 1 ? string.Empty : "s")} ({changed} file{(changed == 1 ? string.Empty : "s")}).",
                    success: true);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            SetError("Could not delete older logs.");
            return false;
        }
    }

    public bool KeepLatest()
    {
        try
        {
            var removed = AppLog.KeepLatestLogs(KeepFiles);
            Refresh();
            if (!IsStatusError)
            {
                SetStatus(
                    removed == 0
                        ? $"There are already at most {KeepFiles} log file{(KeepFiles == 1 ? string.Empty : "s")}."
                        : $"Removed {removed} older log file{(removed == 1 ? string.Empty : "s")}; kept the latest {KeepFiles}.",
                    success: true);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            SetError("Could not delete older log files.");
            return false;
        }
    }

    public bool DeleteAll()
    {
        try
        {
            var removed = AppLog.DeleteAllLogs();
            Refresh();
            if (!IsStatusError)
            {
                SetStatus(
                    removed == 0 ? "No log files to delete." : $"Deleted {removed} log file{(removed == 1 ? string.Empty : "s")}.",
                    success: true);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            SetError("Could not delete logs.");
            return false;
        }
    }

    public bool DeleteFile(string filePath)
    {
        try
        {
            var root = Path.GetFullPath(DirectoryPath);
            var target = Path.GetFullPath(filePath);
            var insideRoot = target.StartsWith(
                root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
            if (!insideRoot || !System.IO.File.Exists(target))
            {
                SetError("Could not delete that log file.");
                return false;
            }

            System.IO.File.Delete(target);
            Refresh();
            if (!IsStatusError)
            {
                SetStatus("Log file deleted.", success: true);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            SetError("Could not delete that log file.");
            return false;
        }
    }

    public void ReportLogExported(string destinationPath) =>
        SetStatus($"Logs exported to {Path.GetFileName(destinationPath)}.", success: true);

    public void ReportLogExportError(string message) =>
        SetError($"Could not export logs: {message}");

    public void ReportLogFolderError(string message) =>
        SetError($"Could not open the logs folder: {message}");

    private void ClearStatus()
    {
        IsStatusSuccess = false;
        IsStatusError = false;
        StatusMessage = string.Empty;
    }

    private void SetStatus(string message, bool success)
    {
        IsStatusSuccess = success;
        IsStatusError = !success;
        StatusMessage = message;
    }

    private void SetError(string message)
    {
        IsStatusSuccess = false;
        IsStatusError = true;
        StatusMessage = message;
    }
}
