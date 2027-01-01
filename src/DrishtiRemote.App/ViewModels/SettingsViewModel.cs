using System.ComponentModel;
using DrishtiRemote.App.Services;
using DrishtiRemote.Core.Net;
using DrishtiRemote.Core.Platform;
using DrishtiRemote.Core.Storage;

namespace DrishtiRemote.App.ViewModels;

public sealed class SettingsViewModel : ObservableObject
{
    private readonly Func<AppSettings> _getSettings;
    private readonly Func<Task> _applyAsync;
    private readonly Action _saveOnly;
    private readonly Action? _requestAppExit;
    private readonly IElevationService _elevation;

    private bool _appliedStartWithWindows;
    private string _elevationStatusMessage = string.Empty;
    private bool _isElevationStatusSuccess;
    private bool _isElevationStatusError;

    private string _deviceId = string.Empty;
    private string _displayName = string.Empty;
    private string _controllerName = string.Empty;
    private string _relayUrl = string.Empty;
    private string _proxyUrl = string.Empty;
    private string _directPortText = string.Empty;
    private bool _allowIncoming = true;
    private bool _allowAttended = true;
    private bool _enableRelay = true;
    private bool _enableDirectListener = true;
    private bool _enableLanDiscovery = true;
    private bool _enableP2P = true;
    private bool _shareAudio;
    private bool _autoAcceptFiles;
    private double _quality = 72;
    private double _maxFps = 18;
    private double _scalePercent = 100;
    private string _selectedTheme = "Dark";
    private bool _startWithWindows;
    private bool _unattendedEnabled;
    private string _newPassword = string.Empty;
    private string _confirmPassword = string.Empty;
    private string _statusMessage = string.Empty;
    private bool _isStatusSuccess;
    private bool _isStatusError;
    private string _logStatusMessage = string.Empty;
    private bool _isLogStatusSuccess;
    private bool _isLogStatusError;
    private decimal _recordingListLimit = AppSettings.DefaultRecordingListLimit;

    public LocalRelayViewModel LocalRelay { get; }

    public UpdateViewModel Update { get; }

    public RecordingsViewModel Recordings { get; }

    public LogsViewModel Logs { get; }

    public SettingsViewModel(
        Func<AppSettings> getSettings,
        Func<Task> applyAsync,
        Action saveOnly,
        ILocalRelayService? relayService = null,
        IUpdateService? updateService = null,
        Action? requestAppExit = null,
        string? recordingsDirectory = null,
        IElevationService? elevationService = null)
    {
        _getSettings = getSettings;
        _applyAsync = applyAsync;
        _saveOnly = saveOnly;
        _requestAppExit = requestAppExit;
        _elevation = elevationService ?? UnavailableElevationService.Instance;

        LocalRelay = new LocalRelayViewModel(relayService ?? UnavailableLocalRelayService.Instance);
        Update = new UpdateViewModel(
            getSettings,
            saveOnly,
            updateService ?? new UnavailableUpdateService(AppInfo.Version),
            requestAppExit);
        Recordings = new RecordingsViewModel(recordingsDirectory, getSettings().RecordingListLimit);
        Logs = new LogsViewModel();

        SaveCommand = new AsyncRelayCommand(
            SaveAsync,
            onError: ex =>
            {
                AppLog.Error("Settings", "Could not save settings", ex);
                SetStatus($"Could not save settings: {ex.Message}", error: true);
            });
        SetPasswordCommand = new AsyncRelayCommand(
            SetPasswordAsync,
            onError: ex =>
            {
                AppLog.Error("Security", "Could not update unattended access", ex);
                SetStatus($"Could not update unattended access: {ex.Message}", error: true);
            });
        RemovePasswordCommand = new AsyncRelayCommand(
            RemovePasswordAsync,
            onError: ex =>
            {
                AppLog.Error("Security", "Could not disable unattended access", ex);
                SetStatus($"Could not disable unattended access: {ex.Message}", error: true);
            });
        RegenerateDeviceIdCommand = new AsyncRelayCommand(
            RegenerateDeviceIdAsync,
            onError: ex =>
            {
                AppLog.Error("Security", "Could not generate a new device ID", ex);
                SetStatus($"Could not generate a new ID: {ex.Message}", error: true);
            });
        RestartElevatedCommand = new RelayCommand(RestartElevated, () => CanRestartElevated);

        LoadFromSettings();
    }

    public AsyncRelayCommand SaveCommand { get; }
    public AsyncRelayCommand SetPasswordCommand { get; }
    public AsyncRelayCommand RemovePasswordCommand { get; }
    public AsyncRelayCommand RegenerateDeviceIdCommand { get; }
    public RelayCommand RestartElevatedCommand { get; }

    public bool IsElevated => _elevation.IsElevated;

    public bool IsElevationSupported => AppPlatform.SupportsElevation;

    public bool CanRestartElevated => IsElevationSupported && !IsElevated;

    public string ElevationStateText => !IsElevationSupported
        ? "Administrator restart is unavailable on this platform"
        : IsElevated
            ? "Running as administrator"
            : "Running as a standard user";

    public string ElevationDetailText => !IsElevationSupported
        ? "Linux builds run with the privileges of the signed-in user. Use your desktop's normal privilege mechanism for system-level administration."
        : IsElevated
            ? "Elevated windows can now receive remote input. Windows still isolates UAC secure-desktop prompts, so Drishti Remote cannot capture or control the UAC prompt itself."
            : "Restart with administrator rights to control elevated apps without Windows blocking input. Windows will ask for UAC consent on the secure desktop; Drishti Remote cannot display or control that secure-desktop prompt itself.";

    public string ElevationStatusMessage
    {
        get => _elevationStatusMessage;
        private set
        {
            if (SetProperty(ref _elevationStatusMessage, value))
            {
                OnPropertyChanged(nameof(HasElevationStatus));
            }
        }
    }

    public bool HasElevationStatus => !string.IsNullOrEmpty(ElevationStatusMessage);

    public bool IsElevationStatusSuccess
    {
        get => _isElevationStatusSuccess;
        private set => SetProperty(ref _isElevationStatusSuccess, value);
    }

    public bool IsElevationStatusError
    {
        get => _isElevationStatusError;
        private set => SetProperty(ref _isElevationStatusError, value);
    }

    public IReadOnlyList<string> Themes { get; } = ["Dark", "Light", "System"];

    public string DeviceId
    {
        get => _deviceId;
        private set
        {
            if (SetProperty(ref _deviceId, value))
            {
                OnPropertyChanged(nameof(FormattedDeviceId));
            }
        }
    }

    public string FormattedDeviceId => DeviceId.Length == 9
        ? $"{DeviceId[..3]} {DeviceId[3..6]} {DeviceId[6..]}"
        : DeviceId;

    public string DisplayName
    {
        get => _displayName;
        set => SetProperty(ref _displayName, value);
    }

    public string ControllerName
    {
        get => _controllerName;
        set => SetProperty(ref _controllerName, value);
    }

    public string RelayUrl
    {
        get => _relayUrl;
        set => SetProperty(ref _relayUrl, value);
    }

    /// <summary>Optional HTTP proxy URL used for relay WebSocket connections; empty means direct.</summary>
    public string ProxyUrl
    {
        get => _proxyUrl;
        set => SetProperty(ref _proxyUrl, value);
    }

    public string DirectPortText
    {
        get => _directPortText;
        set => SetProperty(ref _directPortText, value);
    }

    public bool AllowIncoming
    {
        get => _allowIncoming;
        set => SetProperty(ref _allowIncoming, value);
    }

    public bool AllowAttended
    {
        get => _allowAttended;
        set => SetProperty(ref _allowAttended, value);
    }

    public bool EnableRelay
    {
        get => _enableRelay;
        set => SetProperty(ref _enableRelay, value);
    }

    public bool EnableDirectListener
    {
        get => _enableDirectListener;
        set => SetProperty(ref _enableDirectListener, value);
    }

    public bool EnableLanDiscovery
    {
        get => _enableLanDiscovery;
        set => SetProperty(ref _enableLanDiscovery, value);
    }

    /// <summary>Try direct UDP hole punching through the relay server before falling back to relay.</summary>
    public bool EnableP2P
    {
        get => _enableP2P;
        set => SetProperty(ref _enableP2P, value);
    }

    /// <summary>Opt-in host setting: stream this PC's system audio output to controllers.</summary>
    public bool ShareAudio
    {
        get => _shareAudio;
        set => SetProperty(ref _shareAudio, value);
    }

    /// <summary>When off (default), regular controller-sent files ask before saving.</summary>
    public bool AutoAcceptFiles
    {
        get => _autoAcceptFiles;
        set => SetProperty(ref _autoAcceptFiles, value);
    }

    public double Quality
    {
        get => _quality;
        set
        {
            if (SetProperty(ref _quality, value))
            {
                OnPropertyChanged(nameof(QualityLabel));
            }
        }
    }

    public string QualityLabel => $"{Math.Round(Quality):0}";

    public double MaxFps
    {
        get => _maxFps;
        set
        {
            if (SetProperty(ref _maxFps, value))
            {
                OnPropertyChanged(nameof(MaxFpsLabel));
            }
        }
    }

    public string MaxFpsLabel => $"{Math.Round(MaxFps):0} fps";

    public double ScalePercent
    {
        get => _scalePercent;
        set
        {
            if (SetProperty(ref _scalePercent, value))
            {
                OnPropertyChanged(nameof(ScaleLabel));
            }
        }
    }

    public string ScaleLabel => $"{Math.Round(ScalePercent):0}%";

    public string SelectedTheme
    {
        get => _selectedTheme;
        set => SetProperty(ref _selectedTheme, value);
    }

    public bool StartWithWindows
    {
        get => _startWithWindows;
        set => SetProperty(ref _startWithWindows, value);
    }

    /// <summary>Number of recent recordings shown in the app; changing it saves immediately.</summary>
    public decimal RecordingListLimit
    {
        get => _recordingListLimit;
        set
        {
            var clamped = Math.Clamp(
                (int)Math.Round(value),
                AppSettings.MinRecordingListLimit,
                AppSettings.MaxRecordingListLimit);
            if (!SetProperty(ref _recordingListLimit, clamped))
            {
                return;
            }

            var settings = _getSettings();
            if (settings.RecordingListLimit != clamped)
            {
                settings.RecordingListLimit = clamped;
                _saveOnly();
            }

            Recordings.SetVisibleLimit(clamped);
        }
    }

    public bool UnattendedEnabled
    {
        get => _unattendedEnabled;
        private set
        {
            if (SetProperty(ref _unattendedEnabled, value))
            {
                OnPropertyChanged(nameof(UnattendedStatusText));
            }
        }
    }

    public string UnattendedStatusText => UnattendedEnabled
        ? "Unattended access is ON. Anyone with the saved password can connect without approval."
        : "Unattended access is OFF. Every connection requires the one-time code and your approval.";

    public string NewPassword
    {
        get => _newPassword;
        set => SetProperty(ref _newPassword, value);
    }

    public string ConfirmPassword
    {
        get => _confirmPassword;
        set => SetProperty(ref _confirmPassword, value);
    }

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

    public bool HasStatus => !string.IsNullOrEmpty(StatusMessage);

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

    /// <summary>Folder where rotating app logs are written and exported from.</summary>
    public string LogDirectory => AppLog.LogDirectory;

    public string LogStatusMessage
    {
        get => _logStatusMessage;
        private set
        {
            if (SetProperty(ref _logStatusMessage, value))
            {
                OnPropertyChanged(nameof(HasLogStatus));
            }
        }
    }

    public bool HasLogStatus => !string.IsNullOrEmpty(LogStatusMessage);

    public bool IsLogStatusSuccess
    {
        get => _isLogStatusSuccess;
        private set => SetProperty(ref _isLogStatusSuccess, value);
    }

    public bool IsLogStatusError
    {
        get => _isLogStatusError;
        private set => SetProperty(ref _isLogStatusError, value);
    }

    /// <summary>Shows a success message after logs are exported from the Settings page.</summary>
    public void ReportLogExported(string destinationPath)
    {
        var fileName = Path.GetFileName(destinationPath);
        SetLogStatus($"Logs exported to {fileName}.", success: true);
    }

    /// <summary>Shows a failure message when logs could not be exported.</summary>
    public void ReportLogExportError(string message) =>
        SetLogStatus($"Could not export logs: {message}", error: true);

    /// <summary>Shows a failure message when the logs folder could not be opened.</summary>
    public void ReportLogFolderError(string message) =>
        SetLogStatus($"Could not open the logs folder: {message}", error: true);

    /// <summary>Reloads all fields from the current settings (e.g. after the host was toggled from Home).</summary>
    public void LoadFromSettings()
    {
        OnPropertyChanged(nameof(LogDirectory));
        var s = _getSettings();
        DeviceId = s.DeviceId;
        DisplayName = s.DisplayName;
        ControllerName = s.ControllerName;
        RelayUrl = s.RelayUrl;
        ProxyUrl = s.ProxyUrl;
        DirectPortText = s.DirectPort.ToString();
        AllowIncoming = s.AllowIncoming;
        AllowAttended = s.AllowAttended;
        EnableRelay = s.EnableRelay;
        EnableDirectListener = s.EnableDirectListener;
        EnableLanDiscovery = s.EnableLanDiscovery;
        EnableP2P = s.EnableP2P;
        ShareAudio = s.ShareAudio;
        AutoAcceptFiles = s.AutoAcceptFiles;
        Quality = s.DefaultJpegQuality;
        MaxFps = s.DefaultMaxFps;
        ScalePercent = Math.Round(s.DefaultScale * 100);
        SelectedTheme = s.Theme;
        StartWithWindows = s.StartWithWindows;
        _appliedStartWithWindows = s.StartWithWindows;
        var limit = Math.Clamp(
            s.RecordingListLimit,
            AppSettings.MinRecordingListLimit,
            AppSettings.MaxRecordingListLimit);
        if (_recordingListLimit != limit)
        {
            _recordingListLimit = limit;
            OnPropertyChanged(nameof(RecordingListLimit));
        }

        Logs.DeleteDays = Math.Clamp(s.LogDeleteDays, 1, 365);
        Logs.KeepFiles = Math.Clamp(s.LogKeepFiles, 1, AppSettings.MaxLogKeepFiles);
        UnattendedEnabled = s.UnattendedEnabled && s.GetUnattendedVerifier() is not null;
        LocalRelay.Refresh();
        Update.ReloadFromSettings();
        Recordings.SetVisibleLimit(limit);
        Logs.Refresh();
    }

    public void Dispose()
    {
        LocalRelay.Dispose();
        Update.Dispose();
    }

    private async Task SaveAsync()
    {
        var s = _getSettings();

        var displayName = (DisplayName ?? string.Empty).Trim();
        if (displayName.Length == 0)
        {
            SetStatus("Display name cannot be empty. It is shown to people who connect to this PC.", error: true);
            return;
        }

        if (displayName.Length > 64)
        {
            displayName = displayName[..64];
        }

        var relayInput = (RelayUrl ?? string.Empty).Trim();
        var relayUrl = s.RelayUrl;
        if (EnableRelay)
        {
            if (!EndpointParser.TryNormalizeRelayUrl(relayInput, out var parsed) || parsed is null)
            {
                SetStatus("Relay URL is not valid. Use a ws:// or wss:// address, for example ws://127.0.0.1:47800.", error: true);
                return;
            }

            relayUrl = parsed.ToString().TrimEnd('/');
        }
        else if (EndpointParser.TryNormalizeRelayUrl(relayInput, out var parsedRelay) && parsedRelay is not null)
        {
            relayUrl = parsedRelay.ToString().TrimEnd('/');
        }

        var proxyInput = (ProxyUrl ?? string.Empty).Trim();
        if (!DrishtiRemote.Core.Transport.ProxyRules.TryNormalizeProxyUrl(proxyInput, out var normalizedProxy))
        {
            SetStatus("Proxy URL is not valid. Use an http:// or https:// address without credentials, a path, or a query, or leave it blank.", error: true);
            return;
        }

        var portText = (DirectPortText ?? string.Empty).Trim();
        var port = s.DirectPort;
        if (int.TryParse(portText, out var parsedPort) && parsedPort is >= 1024 and <= 65535)
        {
            port = parsedPort;
        }
        else if (EnableDirectListener)
        {
            SetStatus("Direct port must be a number between 1024 and 65535.", error: true);
            return;
        }

        var theme = Themes.Contains(SelectedTheme) ? SelectedTheme : "Dark";

        s.DisplayName = displayName;
        s.ControllerName = (ControllerName ?? string.Empty).Trim();
        s.AllowIncoming = AllowIncoming;
        s.AllowAttended = AllowAttended;
        s.EnableRelay = EnableRelay;
        s.EnableDirectListener = EnableDirectListener;
        s.EnableLanDiscovery = EnableLanDiscovery;
        s.EnableP2P = EnableP2P;
        s.ShareAudio = ShareAudio;
        s.AutoAcceptFiles = AutoAcceptFiles;
        s.RelayUrl = relayUrl;
        s.ProxyUrl = normalizedProxy ?? string.Empty;
        s.DirectPort = port;
        s.DefaultJpegQuality = Math.Clamp((int)Math.Round(Quality), 30, 95);
        s.DefaultMaxFps = Math.Clamp((int)Math.Round(MaxFps), 5, 30);
        s.DefaultScale = Math.Clamp(Math.Round(ScalePercent), 25, 100) / 100.0;
        s.Theme = theme;
        s.StartWithWindows = StartWithWindows;
        s.RecordingListLimit = Math.Clamp(
            (int)Math.Round(RecordingListLimit),
            AppSettings.MinRecordingListLimit,
            AppSettings.MaxRecordingListLimit);
        s.LogDeleteDays = Math.Clamp(Logs.DeleteDays, 1, 365);
        s.LogKeepFiles = Math.Clamp(Logs.KeepFiles, 1, AppSettings.MaxLogKeepFiles);

        var warning = string.Empty;
        if (StartWithWindows != _appliedStartWithWindows)
        {
            try
            {
                if (!AppPlatform.SetStartupEnabled(StartWithWindows))
                {
                    throw new InvalidOperationException("The operating system did not accept the startup entry.");
                }

                _appliedStartWithWindows = StartWithWindows;
            }
            catch (Exception ex)
            {
                s.StartWithWindows = _appliedStartWithWindows;
                warning = $" Startup could not be updated: {ex.Message}";
            }
        }

        await _applyAsync();
        LoadFromSettings();
        AppLog.Info("Settings", "Settings applied.");
        if (warning.Length > 0)
        {
            SetStatus("Settings saved." + warning, error: true);
        }
        else
        {
            SetStatus("Settings saved and applied.", success: true);
        }
    }

    private async Task SetPasswordAsync()
    {
        var password = NewPassword ?? string.Empty;
        if (password.Length < 8)
        {
            SetStatus("Unattended password must be at least 8 characters.", error: true);
            return;
        }

        if (!string.Equals(password, ConfirmPassword, StringComparison.Ordinal))
        {
            SetStatus("The two passwords do not match.", error: true);
            return;
        }

        var s = _getSettings();
        s.SetUnattendedPassword(password);
        // Persist immediately so an unrelated validation error cannot lose the new verifier.
        _saveOnly();
        await _applyAsync();
        NewPassword = string.Empty;
        ConfirmPassword = string.Empty;
        UnattendedEnabled = true;
        AppLog.Info("Security", "Unattended access enabled.");
        SetStatus("Unattended access enabled. Only a salted verifier is stored on this PC.", success: true);
    }

    private async Task RemovePasswordAsync()
    {
        var s = _getSettings();
        s.ClearUnattendedPassword();
        _saveOnly();
        await _applyAsync();
        UnattendedEnabled = false;
        AppLog.Info("Security", "Unattended access disabled.");
        SetStatus("Unattended access disabled. Approval is required for every connection again.", success: true);
    }

    private async Task RegenerateDeviceIdAsync()
    {
        var s = _getSettings();
        s.DeviceId = AppSettings.GenerateDeviceId();
        _saveOnly();
        await _applyAsync();
        DeviceId = s.DeviceId;
        AppLog.Info("Security", "Device ID regenerated.");
        SetStatus("New device ID generated. Saved connections to the old ID will no longer reach this PC.", success: true);
    }

    private void RestartElevated()
    {
        if (IsElevated)
        {
            return;
        }

        if (!_elevation.StartElevated(out var error))
        {
            SetElevationStatus(error ?? "Could not restart as administrator.", error: true);
            return;
        }

        AppLog.Info("App", "Restarting with administrator privileges.");
        SetElevationStatus("An elevated Drishti Remote is starting. This window will close.", success: true);
        _requestAppExit?.Invoke();
    }

    private void SetElevationStatus(string message, bool success = false, bool error = false)
    {
        IsElevationStatusSuccess = success;
        IsElevationStatusError = error;
        ElevationStatusMessage = message;
    }

    private void SetLogStatus(string message, bool success = false, bool error = false)
    {
        LogStatusMessage = message;
        IsLogStatusSuccess = success;
        IsLogStatusError = error;
    }

    private void SetStatus(string message, bool success = false, bool error = false)
    {
        StatusMessage = message;
        IsStatusSuccess = success;
        IsStatusError = error;
    }
}
