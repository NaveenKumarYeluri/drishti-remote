using System.Globalization;
using Avalonia.Threading;
using DrishtiRemote.App.Services;
using DrishtiRemote.Core.Storage;

namespace DrishtiRemote.App.ViewModels;

/// <summary>
/// Drives the Settings "Updates" card: preferences, manual and scheduled update checks,
/// verified download/staging, skip-version handling, and launching the restart installer.
/// Automatic checks are opt-in (off by default); manual checks always work.
/// </summary>
public sealed class UpdateViewModel : ObservableObject, IDisposable
{
    private readonly Func<AppSettings> _getSettings;
    private readonly Action _saveSettings;
    private readonly IUpdateService _service;
    private readonly Action? _requestAppExit;
    private readonly DispatcherTimer _timer;
    private readonly IReadOnlyList<string> _frequencies =
    [
        AppSettings.UpdateFrequencyDaily,
        AppSettings.UpdateFrequencyWeekly,
        AppSettings.UpdateFrequencyMonthly,
        AppSettings.UpdateFrequencyCustomDays,
    ];

    private CancellationTokenSource? _checkCts;
    private CancellationTokenSource? _downloadCts;
    private UpdateRelease? _availableRelease;
    private UpdateStageResult? _staged;
    private int _started;
    private int _disposed;
    private bool _isChecking;
    private bool _isDownloading;
    private double _downloadProgressPercent;
    private long _downloadBytes;
    private long _downloadTotal;
    private string _statusText = string.Empty;
    private bool _isStatusSuccess;
    private bool _isStatusError;

    public UpdateViewModel(
        Func<AppSettings> getSettings,
        Action saveSettings,
        IUpdateService service,
        Action? requestAppExit = null)
    {
        _getSettings = getSettings ?? throw new ArgumentNullException(nameof(getSettings));
        _saveSettings = saveSettings ?? throw new ArgumentNullException(nameof(saveSettings));
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _requestAppExit = requestAppExit;

        CheckNowCommand = new AsyncRelayCommand(
            () => CheckForUpdatesAsync(),
            () => CanCheckNow,
            onError: ex =>
            {
                AppLog.Error("Update", "Update check failed", ex);
                SetStatus("Could not check for updates. Try again later.", error: true);
            });
        DownloadUpdateCommand = new AsyncRelayCommand(
            () => DownloadUpdateAsync(),
            () => CanDownloadUpdate,
            onError: ex =>
            {
                AppLog.Error("Update", "Update download failed", ex);
                SetStatus("The update could not be downloaded. Try again later.", error: true);
            });
        CancelDownloadCommand = new RelayCommand(() => _downloadCts?.Cancel(), () => CanCancelDownload);
        RestartAndInstallCommand = new RelayCommand(InstallStagedUpdate, () => CanRestartAndInstall);
        SkipVersionCommand = new RelayCommand(SkipAvailableUpdate, () => CanSkipVersion);

        _timer = new DispatcherTimer { Interval = TimeSpan.FromHours(1) };
        _timer.Tick += (_, _) => _ = CheckIfDueSafeAsync();
    }

    public AsyncRelayCommand CheckNowCommand { get; }
    public AsyncRelayCommand DownloadUpdateCommand { get; }
    public RelayCommand CancelDownloadCommand { get; }
    public RelayCommand RestartAndInstallCommand { get; }
    public RelayCommand SkipVersionCommand { get; }

    public string CurrentVersion => _service.CurrentVersion;

    public string CurrentVersionText => $"Installed version: {CurrentVersion}";

    public IReadOnlyList<string> Frequencies => _frequencies;

    /// <summary>Opt-in master switch for scheduled update checks; off by default.</summary>
    public bool AutoCheckUpdates
    {
        get => _getSettings().AutoCheckUpdates;
        set
        {
            var settings = _getSettings();
            if (settings.AutoCheckUpdates == value)
            {
                return;
            }

            settings.AutoCheckUpdates = value;
            _saveSettings();
            OnPropertyChanged();
            if (value && Volatile.Read(ref _started) != 0 && Volatile.Read(ref _disposed) == 0)
            {
                _ = CheckIfDueSafeAsync();
            }
        }
    }

    public string SelectedFrequency
    {
        get
        {
            var frequency = _getSettings().UpdateFrequency;
            return _frequencies.Contains(frequency) ? frequency : AppSettings.UpdateFrequencyWeekly;
        }
        set
        {
            var normalized = _frequencies.Contains(value) ? value : AppSettings.UpdateFrequencyWeekly;
            var settings = _getSettings();
            if (string.Equals(settings.UpdateFrequency, normalized, StringComparison.Ordinal))
            {
                return;
            }

            settings.UpdateFrequency = normalized;
            _saveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsCustomFrequency));
        }
    }

    public bool IsCustomFrequency => string.Equals(
        SelectedFrequency,
        AppSettings.UpdateFrequencyCustomDays,
        StringComparison.Ordinal);

    public decimal CustomDays
    {
        get => _getSettings().UpdateCustomDays;
        set
        {
            var clamped = (int)Math.Clamp(
                Math.Round(value, MidpointRounding.AwayFromZero),
                (decimal)AppSettings.MinUpdateCustomDays,
                (decimal)AppSettings.MaxUpdateCustomDays);
            var settings = _getSettings();
            if (settings.UpdateCustomDays == clamped)
            {
                OnPropertyChanged();
                return;
            }

            settings.UpdateCustomDays = clamped;
            _saveSettings();
            OnPropertyChanged();
        }
    }

    public bool IncludePrereleaseUpdates
    {
        get => _getSettings().UpdateIncludePrereleases;
        set
        {
            var settings = _getSettings();
            if (settings.UpdateIncludePrereleases == value)
            {
                return;
            }

            settings.UpdateIncludePrereleases = value;
            _saveSettings();
            OnPropertyChanged();
        }
    }

    public bool AutoDownloadUpdates
    {
        get => _getSettings().AutoDownloadUpdates;
        set
        {
            var settings = _getSettings();
            if (settings.AutoDownloadUpdates == value)
            {
                return;
            }

            settings.AutoDownloadUpdates = value;
            _saveSettings();
            OnPropertyChanged();
        }
    }

    public string LastCheckedText => UpdateRules.FormatLastChecked(_getSettings().LastUpdateCheckUtc);

    public string StatusText
    {
        get => _statusText;
        private set
        {
            if (SetProperty(ref _statusText, value))
            {
                OnPropertyChanged(nameof(HasStatus));
            }
        }
    }

    public bool HasStatus => !string.IsNullOrEmpty(_statusText);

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

    public bool IsChecking
    {
        get => _isChecking;
        private set
        {
            if (SetProperty(ref _isChecking, value))
            {
                RaiseBusyState();
            }
        }
    }

    public bool IsDownloading
    {
        get => _isDownloading;
        private set
        {
            if (SetProperty(ref _isDownloading, value))
            {
                RaiseBusyState();
            }
        }
    }

    public bool IsBusy => IsChecking || IsDownloading;

    public double DownloadProgressPercent
    {
        get => _downloadProgressPercent;
        private set => SetProperty(ref _downloadProgressPercent, value);
    }

    public string DownloadProgressText
    {
        get
        {
            if (!IsDownloading)
            {
                return string.Empty;
            }

            if (_downloadTotal <= 0)
            {
                return $"{_downloadProgressPercent:0}% \u00B7 {SessionDiagnostics.FormatBytes(_downloadBytes)}";
            }

            return $"{_downloadProgressPercent:0}% \u00B7 {SessionDiagnostics.FormatBytes(_downloadBytes)} of {SessionDiagnostics.FormatBytes(_downloadTotal)}";
        }
    }

    public bool HasAvailableUpdate => _availableRelease is not null;

    public string AvailableVersion => _availableRelease?.Version ?? string.Empty;

    public string AvailableTitle => _availableRelease is null
        ? string.Empty
        : $"Version {_availableRelease.Version} is available";

    public string AvailableSizeText => _availableRelease is null
        ? string.Empty
        : SessionDiagnostics.FormatBytes(_availableRelease.SizeBytes);

    public string AvailablePublishedText => _availableRelease?.PublishedAtUtc is { } published
        ? $"Released {published.ToLocalTime().ToString("MMM d, yyyy", CultureInfo.InvariantCulture)}"
        : string.Empty;

    public bool HasAvailablePublishedText => !string.IsNullOrEmpty(AvailablePublishedText);

    public string AvailableNotes => _availableRelease?.Notes ?? string.Empty;

    public bool HasAvailableNotes => !string.IsNullOrWhiteSpace(AvailableNotes);

    public bool HasStagedUpdate => _staged is not null;

    public string StagedVersion => _staged?.Version ?? string.Empty;

    public bool CanCheckNow => !IsBusy;

    public bool CanDownloadUpdate => _availableRelease is not null && _staged is null && !IsBusy;

    public bool CanCancelDownload => IsDownloading;

    public bool CanRestartAndInstall => _staged is not null && !IsBusy;

    public bool CanSkipVersion => _availableRelease is not null && _staged is null && !IsBusy;

    /// <summary>Reloads preference fields after settings were reloaded from disk.</summary>
    public void ReloadFromSettings()
    {
        OnPropertyChanged(nameof(AutoCheckUpdates));
        OnPropertyChanged(nameof(SelectedFrequency));
        OnPropertyChanged(nameof(IsCustomFrequency));
        OnPropertyChanged(nameof(CustomDays));
        OnPropertyChanged(nameof(IncludePrereleaseUpdates));
        OnPropertyChanged(nameof(AutoDownloadUpdates));
        OnPropertyChanged(nameof(LastCheckedText));
    }

    /// <summary>Starts the periodic due-check timer, cleans stale staged updates, and checks once if due.</summary>
    public void StartAutomaticChecks()
    {
        if (Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        try
        {
            _service.CleanupOldUpdates();
        }
        catch (Exception ex)
        {
            AppLog.Error("Update", "Could not clean old update files", ex);
        }

        _timer.Start();
        _ = CheckIfDueSafeAsync();
    }

    internal async Task CheckIfDueAsync(CancellationToken cancellationToken = default)
    {
        var settings = _getSettings();
        if (!settings.AutoCheckUpdates || IsBusy || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (!UpdateRules.IsDue(
                settings.LastUpdateCheckUtc,
                settings.UpdateFrequency,
                settings.UpdateCustomDays,
                DateTimeOffset.UtcNow))
        {
            return;
        }

        await CheckForUpdatesAsync(cancellationToken);
    }

    internal async Task CheckForUpdatesAsync(CancellationToken cancellationToken = default)
    {
        if (IsBusy || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _checkCts?.Dispose();
        var checkCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _checkCts = checkCts;
        IsChecking = true;
        SetStatus("Checking for updates\u2026");

        try
        {
            var settings = _getSettings();
            var result = await _service.CheckForUpdatesAsync(settings.UpdateIncludePrereleases, checkCts.Token);
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            settings.LastUpdateCheckUtc = DateTimeOffset.UtcNow;
            try
            {
                _saveSettings();
            }
            catch (Exception ex)
            {
                AppLog.Error("Update", "Could not save the last update check time", ex);
            }

            OnPropertyChanged(nameof(LastCheckedText));
            AppLog.Info("Update", $"Update check finished: {result.Status}.");

            if (result.Status == UpdateCheckStatus.Failed)
            {
                SetStatus(result.Message, error: true);
                return;
            }

            if (result.Status != UpdateCheckStatus.UpdateAvailable || result.Release is null)
            {
                ClearAvailableUpdate();
                SetStatus(result.Message, success: true);
                return;
            }

            var release = result.Release;
            if (UpdateVersion.TryParse(settings.SkippedUpdateVersion, out var skipped) &&
                UpdateVersion.TryParse(release.Version, out var latest) &&
                latest.CompareTo(skipped) <= 0)
            {
                ClearAvailableUpdate();
                SetStatus($"Version {release.Version} is skipped. You will be notified when a newer version is available.");
                return;
            }

            SetAvailableUpdate(release);
            SetStatus($"Version {release.Version} is available.", success: true);
            if (settings.AutoDownloadUpdates && !IsDownloading)
            {
                IsChecking = false;
                await DownloadUpdateAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                SetStatus("The update check was canceled.");
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Update", "Update check failed", ex);
            if (Volatile.Read(ref _disposed) == 0)
            {
                SetStatus("Could not check for updates. Try again later.", error: true);
            }
        }
        finally
        {
            IsChecking = false;
            if (ReferenceEquals(_checkCts, checkCts))
            {
                _checkCts = null;
            }

            checkCts.Dispose();
        }
    }

    internal async Task DownloadUpdateAsync(CancellationToken cancellationToken = default)
    {
        var release = _availableRelease;
        if (release is null ||
            IsBusy ||
            _staged is not null ||
            Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        IsDownloading = true;
        _downloadBytes = 0;
        _downloadTotal = release.SizeBytes;
        DownloadProgressPercent = 0;
        RaiseProgressChanged();
        SetStatus($"Downloading version {release.Version}\u2026");
        AppLog.Info("Update", $"Downloading update {release.Version}.");

        using var downloadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _downloadCts = downloadCts;
        var progress = new UiProgress<UpdateDownloadProgress>(update =>
        {
            if (!IsDownloading || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _downloadBytes = update.BytesReceived;
            _downloadTotal = update.TotalBytes;
            DownloadProgressPercent = update.Percent;
            RaiseProgressChanged();
        });

        try
        {
            var result = await _service.DownloadAndStageAsync(release, progress, downloadCts.Token);
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (result.Canceled)
            {
                SetStatus("Update download canceled.");
                return;
            }

            if (!result.Success)
            {
                AppLog.Warn("Update", $"Update download failed: {result.ErrorMessage}");
                SetStatus(result.ErrorMessage ?? "The update could not be downloaded.", error: true);
                return;
            }

            _staged = result;
            DownloadProgressPercent = 100;
            OnPropertyChanged(nameof(HasStagedUpdate));
            OnPropertyChanged(nameof(StagedVersion));
            SetStatus($"Version {release.Version} is downloaded and verified. Restart Drishti Remote to install it.", success: true);
            AppLog.Info("Update", $"Update {release.Version} downloaded and verified.");
        }
        catch (OperationCanceledException)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                SetStatus("Update download canceled.");
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Update", "Update download failed", ex);
            if (Volatile.Read(ref _disposed) == 0)
            {
                SetStatus("The update could not be downloaded. Try again later.", error: true);
            }
        }
        finally
        {
            if (ReferenceEquals(_downloadCts, downloadCts))
            {
                _downloadCts = null;
            }

            IsDownloading = false;
            OnPropertyChanged(nameof(DownloadProgressText));
            RaiseBusyState();
        }
    }

    internal void InstallStagedUpdate()
    {
        var release = _availableRelease;
        var staged = _staged;
        if (release is null || staged is null || IsBusy)
        {
            return;
        }

        UpdateInstallResult result;
        try
        {
            result = _service.LaunchInstaller(release, staged);
        }
        catch (Exception ex)
        {
            AppLog.Error("Update", "Could not start the update installer", ex);
            SetStatus("Could not start the update installer.", error: true);
            return;
        }

        if (!result.Success)
        {
            AppLog.Warn("Update", $"Could not launch update installer: {result.ErrorMessage}");
            SetStatus(result.ErrorMessage ?? "Could not start the update installer.", error: true);
            return;
        }

        SetStatus($"Restarting to install version {release.Version}\u2026", success: true);
        AppLog.Info("Update", $"Launching update installer for {release.Version}.");
        _requestAppExit?.Invoke();
    }

    internal void SkipAvailableUpdate()
    {
        var release = _availableRelease;
        if (release is null || IsBusy)
        {
            return;
        }

        var settings = _getSettings();
        settings.SkippedUpdateVersion = release.Version;
        try
        {
            _saveSettings();
        }
        catch (Exception ex)
        {
            AppLog.Error("Update", "Could not save the skipped update version", ex);
        }

        ClearAvailableUpdate();
        SetStatus($"Version {release.Version} skipped. You will be notified when a newer version is available.");
        AppLog.Info("Update", $"Skipped update version {release.Version}.");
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
            _downloadCts?.Cancel();
        }
        catch
        {
            // ignored
        }

        try
        {
            _checkCts?.Cancel();
        }
        catch
        {
            // ignored
        }
    }

    private async Task CheckIfDueSafeAsync()
    {
        try
        {
            await CheckIfDueAsync();
        }
        catch (Exception ex)
        {
            AppLog.Error("Update", "Scheduled update check failed", ex);
        }
    }

    private void SetAvailableUpdate(UpdateRelease release)
    {
        _availableRelease = release;
        _staged = null;
        OnPropertyChanged(nameof(HasAvailableUpdate));
        OnPropertyChanged(nameof(AvailableVersion));
        OnPropertyChanged(nameof(AvailableTitle));
        OnPropertyChanged(nameof(AvailableSizeText));
        OnPropertyChanged(nameof(AvailablePublishedText));
        OnPropertyChanged(nameof(HasAvailablePublishedText));
        OnPropertyChanged(nameof(AvailableNotes));
        OnPropertyChanged(nameof(HasAvailableNotes));
        OnPropertyChanged(nameof(HasStagedUpdate));
        OnPropertyChanged(nameof(StagedVersion));
        RaiseBusyState();
    }

    private void ClearAvailableUpdate()
    {
        if (_availableRelease is null && _staged is null)
        {
            return;
        }

        _availableRelease = null;
        _staged = null;
        _downloadBytes = 0;
        _downloadTotal = 0;
        DownloadProgressPercent = 0;
        OnPropertyChanged(nameof(HasAvailableUpdate));
        OnPropertyChanged(nameof(AvailableVersion));
        OnPropertyChanged(nameof(AvailableTitle));
        OnPropertyChanged(nameof(AvailableSizeText));
        OnPropertyChanged(nameof(AvailablePublishedText));
        OnPropertyChanged(nameof(HasAvailablePublishedText));
        OnPropertyChanged(nameof(AvailableNotes));
        OnPropertyChanged(nameof(HasAvailableNotes));
        OnPropertyChanged(nameof(HasStagedUpdate));
        OnPropertyChanged(nameof(StagedVersion));
        RaiseProgressChanged();
        RaiseBusyState();
    }

    private void RaiseProgressChanged()
    {
        OnPropertyChanged(nameof(DownloadProgressPercent));
        OnPropertyChanged(nameof(DownloadProgressText));
    }

    private void RaiseBusyState()
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanCheckNow));
        OnPropertyChanged(nameof(CanDownloadUpdate));
        OnPropertyChanged(nameof(CanCancelDownload));
        OnPropertyChanged(nameof(CanRestartAndInstall));
        OnPropertyChanged(nameof(CanSkipVersion));
        OnPropertyChanged(nameof(DownloadProgressText));
        CheckNowCommand.RaiseCanExecuteChanged();
        DownloadUpdateCommand.RaiseCanExecuteChanged();
        CancelDownloadCommand.RaiseCanExecuteChanged();
        RestartAndInstallCommand.RaiseCanExecuteChanged();
        SkipVersionCommand.RaiseCanExecuteChanged();
    }

    private void SetStatus(string message, bool success = false, bool error = false)
    {
        IsStatusSuccess = success;
        IsStatusError = error;
        StatusText = message;
    }

    private sealed class UiProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value)
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                onReport(value);
            }
            else
            {
                Dispatcher.UIThread.Post(() => onReport(value));
            }
        }
    }
}
