using System.Collections.ObjectModel;
using System.Globalization;
using DrishtiRemote.App.Services;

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

/// <summary>Lists recent .drishtirec recordings from the local recordings folder for Settings.</summary>
public sealed class RecordingsViewModel : ObservableObject
{
    private const int MaxRows = 50;
    private string _statusMessage = string.Empty;
    private bool _isStatusError;

    public RecordingsViewModel(string? recordingsDirectory = null)
    {
        DirectoryPath = string.IsNullOrWhiteSpace(recordingsDirectory)
            ? SessionRecordingConstants.DefaultRecordingsDirectory
            : recordingsDirectory.Trim();
        RefreshCommand = new RelayCommand(Refresh);
        Refresh();
    }

    public string DirectoryPath { get; }
    public ObservableCollection<RecordingRow> Items { get; } = [];
    public RelayCommand RefreshCommand { get; }

    public bool HasItems => Items.Count > 0;
    public bool IsEmpty => Items.Count == 0;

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

    public void Refresh()
    {
        Items.Clear();
        try
        {
            if (System.IO.Directory.Exists(DirectoryPath))
            {
                var files = new System.IO.DirectoryInfo(DirectoryPath).GetFiles("*" + SessionRecordingConstants.FileExtension);
                var rows = new List<RecordingRow>();
                foreach (var file in files)
                {
                    if (SessionRecordingFile.TryReadSummary(file.FullName, out var summary) && summary is not null)
                    {
                        rows.Add(new RecordingRow
                        {
                            FilePath = summary.FilePath,
                            FileName = summary.FileName,
                            HostName = summary.HostName,
                            StartedUtc = summary.StartedUtc,
                            SizeBytes = summary.SizeBytes,
                        });
                    }
                }

                foreach (var row in rows
                             .OrderByDescending(r => r.StartedUtc)
                             .ThenByDescending(r => r.FileName, StringComparer.OrdinalIgnoreCase)
                             .Take(MaxRows))
                {
                    Items.Add(row);
                }
            }

            IsStatusError = false;
            StatusMessage = string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            SetError("Could not read the recordings folder.");
        }

        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(IsEmpty));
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
