using System.Diagnostics;
using System.Globalization;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using DrishtiRemote.App.Services;

namespace DrishtiRemote.App.ViewModels;

/// <summary>Drives the playback window for a .drishtirec session recording.</summary>
public sealed class RecordingPlayerViewModel : ObservableObject, IDisposable
{
    private readonly SessionRecordingFile _recording;
    private readonly DispatcherTimer _timer;
    private readonly object _decodeLock = new();

    private double _positionMs;
    private bool _isPlaying;
    private int _currentFrameIndex = -1;
    private Bitmap? _videoSource;
    private int _pendingDecodeIndex = -1;
    private bool _decodeRunning;
    private int _disposed;
    private long _lastTickTimestamp;
    private CancellationTokenSource? _exportCts;
    private bool _isExporting;
    private double _exportProgressPercent;
    private string _exportStatusMessage = string.Empty;
    private bool _isExportStatusSuccess;
    private bool _isExportStatusError;
    private string _selectedExportResolution = "Original";

    public RecordingPlayerViewModel(string filePath)
    {
        _recording = SessionRecordingFile.Open(filePath);
        TogglePlayCommand = new RelayCommand(TogglePlay);
        CancelExportCommand = new RelayCommand(CancelExport, () => IsExporting);
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _timer.Tick += (_, _) => OnTimerTick();
        UpdateFrameForPosition();
    }

    public string FilePath => _recording.FilePath;
    public string WindowTitle => $"Recording \u2014 {Path.GetFileName(_recording.FilePath)}";
    public string HeaderTitle => string.IsNullOrWhiteSpace(_recording.Metadata.HostName) ? "Session recording" : _recording.Metadata.HostName;

    public string HeaderSubtitle =>
        $"{_recording.Metadata.StartedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} \u00B7 {_recording.Frames.Count} frames \u00B7 {FormatTime(DurationMs)}";

    public double DurationMs => _recording.DurationMs;
    public double PositionMs
    {
        get => _positionMs;
        set => SetPosition(value);
    }

    public string PositionText => $"{FormatTime(_positionMs)} / {FormatTime(DurationMs)}";
    public RelayCommand TogglePlayCommand { get; }
    public RelayCommand CancelExportCommand { get; }

    public bool IsExporting
    {
        get => _isExporting;
        private set
        {
            if (SetProperty(ref _isExporting, value))
            {
                OnPropertyChanged(nameof(CanExport));
                OnPropertyChanged(nameof(ExportButtonText));
                OnPropertyChanged(nameof(ExportMovButtonText));
                OnPropertyChanged(nameof(IsExportProgressVisible));
                CancelExportCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool CanExport => !IsExporting && _recording.Frames.Count > 0;

    public string ExportButtonText => IsExporting ? "Exporting..." : "Export AVI";

    public string ExportMovButtonText => IsExporting ? "Exporting..." : "Export MOV";

    public IReadOnlyList<string> ExportResolutionOptions { get; } = ["Original", "1920 px", "1280 px", "720 px"];

    /// <summary>Longest-side cap used when exporting MOV (Original copies JPEG frames unchanged).</summary>
    public string SelectedExportResolution
    {
        get => _selectedExportResolution;
        set => SetProperty(ref _selectedExportResolution, string.IsNullOrWhiteSpace(value) ? "Original" : value);
    }

    public RecordingExportOptions CurrentExportOptions() => new()
    {
        MaxDimension = SelectedExportResolution switch
        {
            "1920 px" => 1920,
            "1280 px" => 1280,
            "720 px" => 720,
            _ => 0,
        },
    };

    public bool IsExportProgressVisible => IsExporting;

    public double ExportProgressPercent
    {
        get => _exportProgressPercent;
        private set => SetProperty(ref _exportProgressPercent, value);
    }

    public string ExportStatusMessage
    {
        get => _exportStatusMessage;
        private set
        {
            if (SetProperty(ref _exportStatusMessage, value))
            {
                OnPropertyChanged(nameof(HasExportStatus));
            }
        }
    }

    public bool HasExportStatus => !string.IsNullOrEmpty(ExportStatusMessage);

    public bool IsExportStatusSuccess
    {
        get => _isExportStatusSuccess;
        private set => SetProperty(ref _isExportStatusSuccess, value);
    }

    public bool IsExportStatusError
    {
        get => _isExportStatusError;
        private set => SetProperty(ref _isExportStatusError, value);
    }

    /// <summary>Exports the recording to a standard MJPEG AVI file (temp .part then atomic move).</summary>
    public Task<RecordingExportResult> ExportAviAsync(string outputPath) =>
        RunExportAsync((progress, token) => Task.Run(
            () => RecordingAviExporter.Export(_recording, outputPath, progress, token),
            token));

    /// <summary>
    /// Exports the recording to a variable-framerate QuickTime MOV (MJPEG), optionally re-encoding
    /// frames to a capped resolution with [RecordingExportOptions.MaxDimension].
    /// </summary>
    public Task<RecordingExportResult> ExportMovAsync(string outputPath, RecordingExportOptions? options = null) =>
        RunExportAsync((progress, token) => Task.Run(
            () => RecordingMovExporter.Export(_recording, outputPath, options ?? CurrentExportOptions(), progress, token),
            token));

    private async Task<RecordingExportResult> RunExportAsync(
        Func<IProgress<double>, CancellationToken, Task<RecordingExportResult>> exportAsync)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return RecordingExportResult.Fail("The recording window is closed.");
        }

        if (IsExporting)
        {
            return RecordingExportResult.Fail("An export is already in progress.");
        }

        var cts = new CancellationTokenSource();
        _exportCts = cts;
        SetExportStatus(string.Empty);
        ExportProgressPercent = 0;
        IsExporting = true;
        try
        {
            var progress = new DispatcherExportProgress(value => ExportProgressPercent = value);
            var result = await exportAsync(progress, cts.Token).ConfigureAwait(true);
            if (Volatile.Read(ref _disposed) != 0)
            {
                return result;
            }

            if (result.Success)
            {
                ExportProgressPercent = 100;
                SetExportStatus($"Exported {result.FrameCount} frames to {result.OutputPath}.", success: true);
            }
            else if (result.Canceled)
            {
                SetExportStatus("Export canceled.");
            }
            else
            {
                SetExportStatus($"Export failed: {result.ErrorMessage ?? "unknown error"}", error: true);
            }

            return result;
        }
        catch (Exception ex)
        {
            var failed = RecordingExportResult.Fail(ex.Message);
            if (Volatile.Read(ref _disposed) == 0)
            {
                SetExportStatus($"Export failed: {ex.Message}", error: true);
            }

            return failed;
        }
        finally
        {
            if (ReferenceEquals(_exportCts, cts))
            {
                _exportCts = null;
            }

            cts.Dispose();
            if (Volatile.Read(ref _disposed) == 0)
            {
                IsExporting = false;
            }
        }
    }

    public void ReportExportError(string message) => SetExportStatus(message, error: true);

    public void CancelExport()
    {
        try
        {
            _exportCts?.Cancel();
        }
        catch
        {
            // ignored
        }
    }

    public bool IsPlaying
    {
        get => _isPlaying;
        private set
        {
            if (SetProperty(ref _isPlaying, value))
            {
                OnPropertyChanged(nameof(PlayPauseButtonText));
            }
        }
    }

    public string PlayPauseButtonText => IsPlaying ? "Pause" : "Play";

    public Bitmap? VideoSource
    {
        get => _videoSource;
        private set => SetProperty(ref _videoSource, value);
    }

    internal int CurrentFrameIndex => _currentFrameIndex;

    public string FrameInfoText
    {
        get
        {
            if (_currentFrameIndex < 0 || _currentFrameIndex >= _recording.Frames.Count)
            {
                return string.Empty;
            }

            var frame = _recording.Frames[_currentFrameIndex];
            return $"{frame.Width}\u00D7{frame.Height}";
        }
    }

    /// <summary>Advances playback by a known interval (used by the timer and deterministic tests).</summary>
    internal void Advance(TimeSpan delta)
    {
        if (!_isPlaying || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var next = _positionMs + Math.Max(0, delta.TotalMilliseconds);
        if (next >= DurationMs)
        {
            SetPosition(DurationMs);
            IsPlaying = false;
            _timer.Stop();
            return;
        }

        SetPosition(next);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _timer.Stop();
        try
        {
            _exportCts?.Cancel();
        }
        catch
        {
            // ignored
        }

        lock (_decodeLock)
        {
            _pendingDecodeIndex = -1;
            _decodeRunning = false;
        }

        void Release()
        {
            var old = VideoSource;
            VideoSource = null;
            old?.Dispose();
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            Release();
        }
        else
        {
            Dispatcher.UIThread.Post(Release);
        }
    }

    internal static string FormatTime(double milliseconds)
    {
        var totalSeconds = Math.Max(0, (long)(milliseconds / 1000));
        return $"{totalSeconds / 60}:{totalSeconds % 60:00}";
    }

    private void SetExportStatus(string message, bool success = false, bool error = false)
    {
        IsExportStatusSuccess = success;
        IsExportStatusError = error;
        ExportStatusMessage = message;
    }

    private void TogglePlay()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (IsPlaying)
        {
            IsPlaying = false;
            _timer.Stop();
            return;
        }

        if (_recording.Frames.Count == 0)
        {
            return;
        }

        if (_positionMs >= DurationMs)
        {
            SetPosition(0);
        }

        IsPlaying = true;
        _lastTickTimestamp = Stopwatch.GetTimestamp();
        _timer.Start();
    }

    private void OnTimerTick()
    {
        if (!IsPlaying || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var now = Stopwatch.GetTimestamp();
        var elapsedMs = Math.Clamp(Stopwatch.GetElapsedTime(_lastTickTimestamp, now).TotalMilliseconds, 0, 1000);
        _lastTickTimestamp = now;
        Advance(TimeSpan.FromMilliseconds(elapsedMs));
    }

    private void SetPosition(double value)
    {
        var max = Math.Max(0, DurationMs);
        var clamped = Math.Clamp(double.IsFinite(value) ? value : 0, 0, max);
        if (Math.Abs(clamped - _positionMs) < 0.001)
        {
            return;
        }

        _positionMs = clamped;
        OnPropertyChanged(nameof(PositionMs));
        OnPropertyChanged(nameof(PositionText));
        UpdateFrameForPosition();
    }

    private void UpdateFrameForPosition()
    {
        var frames = _recording.Frames;
        if (frames.Count == 0)
        {
            return;
        }

        var low = 0;
        var high = frames.Count - 1;
        var found = 0;
        while (low <= high)
        {
            var mid = low + ((high - low) / 2);
            if (frames[mid].TimestampMs <= _positionMs)
            {
                found = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        if (found == _currentFrameIndex)
        {
            return;
        }

        _currentFrameIndex = found;
        OnPropertyChanged(nameof(FrameInfoText));
        RequestDecode(found);
    }

    private void RequestDecode(int index)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        lock (_decodeLock)
        {
            _pendingDecodeIndex = index;
            if (_decodeRunning)
            {
                return;
            }

            _decodeRunning = true;
        }

        _ = Task.Run(DecodeLoop);
    }

    private void DecodeLoop()
    {
        while (true)
        {
            int index;
            lock (_decodeLock)
            {
                index = _pendingDecodeIndex;
                _pendingDecodeIndex = -1;
                if (index < 0 || Volatile.Read(ref _disposed) != 0)
                {
                    _decodeRunning = false;
                    return;
                }
            }

            Bitmap? bitmap = null;
            try
            {
                var data = _recording.ReadFrameData(index);
                using var stream = new MemoryStream(data);
                bitmap = new Bitmap(stream);
            }
            catch
            {
                // Corrupt/unreadable frames and headless tests without a render interface skip decode.
            }

            if (bitmap is null)
            {
                continue;
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                bitmap.Dispose();
                lock (_decodeLock)
                {
                    _decodeRunning = false;
                }

                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    bitmap.Dispose();
                    return;
                }

                var old = VideoSource;
                VideoSource = bitmap;
                old?.Dispose();
            });
        }
    }

    private sealed class DispatcherExportProgress(Action<double> onReport) : IProgress<double>
    {
        public void Report(double value) => Dispatcher.UIThread.Post(() => onReport(value));
    }
}
