using System.Collections.ObjectModel;
using System.Globalization;
using DrishtiRemote.App.Services;
using DrishtiRemote.Core.Storage;

namespace DrishtiRemote.App.ViewModels;

public sealed class RecordingRow
{
    public required string FilePath { get; init; }
    public required string FileName { get; init; }
    public string HostName { get; init; } = string.Empty;
    public DateTimeOffset StartedUtc { get; init; }
    public long SizeBytes { get; init; }

    public string StartedText => StartedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    public string SizeText => SessionDiagnostics.FormatBytes(SizeBytes);
    public string DetailText => string.IsNullOrWhiteSpace(HostName)
        ? $"{StartedText} \u00B7 {SizeText}"
        : $"{HostName} \u00B7 {StartedText} \u00B7 {SizeText}";
}

/// <summary>Lists recent .drishtirec recordings from the local recordings folder.</summary>
public sealed class RecordingsViewModel : ObservableObject
{
    private int _visibleLimit;
    private int _totalCount;
    private string _statusMessage = string.Empty;
    private bool _isStatusError;

    public RecordingsViewModel(
        string? recordingsDirectory = null,
        int visibleLimit = AppSettings.DefaultRecordingListLimit)
    {
        DirectoryPath = string.IsNullOrWhiteSpace(recordingsDirectory)
            ? SessionRecordingConstants.DefaultRecordingsDirectory
            : recordingsDirectory.Trim();
        _visibleLimit = Math.Clamp(visibleLimit, AppSettings.MinRecordingListLimit, AppSettings.MaxRecordingListLimit);
        RefreshCommand = new RelayCommand(Refresh);
        DeleteRecordingCommand = new RelayCommand(
            parameter =>
            {
                if (parameter is string path)
                {
                    DeleteRecording(path);
                }
                else if (parameter is RecordingRow row)
                {
                    DeleteRecording(row.FilePath);
                }
            });
        Refresh();
    }

    public string DirectoryPath { get; }
    public ObservableCollection<RecordingRow> Items { get; } = [];
    public RelayCommand RefreshCommand { get; }
    public RelayCommand DeleteRecordingCommand { get; }

    public bool HasItems => Items.Count > 0;
    public bool IsEmpty => Items.Count == 0;

    public int VisibleLimit
    {
        get => _visibleLimit;
        private set => SetProperty(ref _visibleLimit, value);
    }

    public int TotalCount
    {
        get => _totalCount;
        private set
        {
            if (SetProperty(ref _totalCount, value))
            {
                OnPropertyChanged(nameof(IsTruncated));
                OnPropertyChanged(nameof(SummaryText));
            }
        }
    }

    public bool IsTruncated => TotalCount > Items.Count;

    public string SummaryText => Items.Count == 0
        ? string.Empty
        : IsTruncated
            ? $"Showing the latest {Items.Count} of {TotalCount} recordings. Older recordings are still in the folder."
            : $"Showing {Items.Count} recording{(Items.Count == 1 ? string.Empty : "s")}.";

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

    public bool IsStatusError
    {
        get => _isStatusError;
        private set => SetProperty(ref _isStatusError, value);
    }

    public void SetVisibleLimit(int limit)
    {
        var normalized = Math.Clamp(limit, AppSettings.MinRecordingListLimit, AppSettings.MaxRecordingListLimit);
        VisibleLimit = normalized;
        Refresh();
    }

    public void Refresh()
    {
        Items.Clear();
        try
        {
            var allRows = new List<RecordingRow>();
            if (System.IO.Directory.Exists(DirectoryPath))
            {
                var files = new System.IO.DirectoryInfo(DirectoryPath).GetFiles("*" + SessionRecordingConstants.FileExtension);
                foreach (var file in files)
                {
                    if (SessionRecordingFile.TryReadSummary(file.FullName, out var summary) && summary is not null)
                    {
                        allRows.Add(new RecordingRow
                        {
                            FilePath = summary.FilePath,
                            FileName = summary.FileName,
                            HostName = summary.HostName,
                            StartedUtc = summary.StartedUtc,
                            SizeBytes = summary.SizeBytes,
                        });
                    }
                }
            }

            var ordered = allRows
                .OrderByDescending(r => r.StartedUtc)
                .ThenByDescending(r => r.FileName, StringComparer.OrdinalIgnoreCase)
                .ToList();
            TotalCount = ordered.Count;
            foreach (var row in ordered.Take(VisibleLimit))
            {
                Items.Add(row);
            }

            IsStatusError = false;
            StatusMessage = string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            TotalCount = 0;
            SetError("Could not read the recordings folder.");
        }

        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(IsTruncated));
        OnPropertyChanged(nameof(SummaryText));
    }

    /// <summary>Deletes one recording inside the recordings folder and refreshes the list.</summary>
    public bool DeleteRecording(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            SetError("Could not delete the recording.");
            return false;
        }

        try
        {
            var root = System.IO.Path.GetFullPath(DirectoryPath);
            var target = System.IO.Path.GetFullPath(filePath);
            var insideRoot = target.StartsWith(
                root.TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
            if (!insideRoot ||
                !string.Equals(System.IO.Path.GetExtension(target), SessionRecordingConstants.FileExtension, StringComparison.OrdinalIgnoreCase) ||
                !System.IO.File.Exists(target))
            {
                SetError("Could not delete the recording.");
                return false;
            }

            System.IO.File.Delete(target);
            AppLog.Info("Recording", "Deleted a local session recording.");
            Refresh();
            if (!IsStatusError)
            {
                StatusMessage = "Recording deleted.";
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            AppLog.Warn("Recording", "Could not delete the recording.");
            SetError("Could not delete the recording.");
            return false;
        }
    }

    public string EnsureDirectory()
    {
        System.IO.Directory.CreateDirectory(DirectoryPath);
        return DirectoryPath;
    }

    public void ReportFolderError(string message) => SetError(message);

    public void ReportPlaybackError(string message) => SetError(message);

    private void SetError(string message)
    {
        IsStatusError = true;
        StatusMessage = message;
    }
}
