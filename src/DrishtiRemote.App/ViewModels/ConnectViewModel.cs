using System.Collections.ObjectModel;
using DrishtiRemote.Core.Net;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Services;
using DrishtiRemote.Core.Storage;

namespace DrishtiRemote.App.ViewModels;

public sealed class SavedDeviceRow
{
    public required string Name { get; init; }
    public required string Target { get; init; }
    public required string Mode { get; init; }
    public required string ModeLabel { get; init; }
    public required string LastUsedText { get; init; }
    public string Glyph => Mode == "direct" ? "\uE7F4" : "\uE774";
    public string Subtitle => $"{Target} · {ModeLabel} · Last used {LastUsedText}";
}

public sealed class ConnectViewModel : ObservableObject
{
    private readonly Func<AppSettings> _getSettings;
    private readonly Action _saveSettings;
    private readonly Action<ControllerService, ControllerSessionInfo, ControllerConnectRequest> _onConnected;

    private bool _isRelayMode = true;
    private string _target = string.Empty;
    private string _secret = string.Empty;
    private bool _usePassword;
    private bool _isViewOnly;
    private string _controllerName = string.Empty;
    private bool _isBusy;
    private string _error = string.Empty;
    private string _statusText = string.Empty;

    public ConnectViewModel(
        Func<AppSettings> getSettings,
        Action saveSettings,
        Action<ControllerService, ControllerSessionInfo, ControllerConnectRequest> onConnected)
    {
        _getSettings = getSettings;
        _saveSettings = saveSettings;
        _onConnected = onConnected;

        SelectRelayModeCommand = new RelayCommand(() => IsRelayMode = true);
        SelectDirectModeCommand = new RelayCommand(() => IsRelayMode = false);
        SelectCodeCommand = new RelayCommand(() => UsePassword = false);
        SelectPasswordCommand = new RelayCommand(() => UsePassword = true);
        ConnectCommand = new AsyncRelayCommand(ConnectAsync, onError: ex =>
        {
            IsBusy = false;
            Error = $"Unexpected error: {ex.Message}";
        });
        UseSavedDeviceCommand = new RelayCommand(p =>
        {
            if (p is SavedDeviceRow row)
            {
                UseSavedDevice(row);
            }
        });
        RemoveSavedDeviceCommand = new RelayCommand(p =>
        {
            if (p is SavedDeviceRow row)
            {
                RemoveSavedDevice(row);
            }
        });

        _controllerName = getSettings().EffectiveControllerName;
        RefreshSavedDevices();
    }

    public RelayCommand SelectRelayModeCommand { get; }
    public RelayCommand SelectDirectModeCommand { get; }
    public RelayCommand SelectCodeCommand { get; }
    public RelayCommand SelectPasswordCommand { get; }
    public AsyncRelayCommand ConnectCommand { get; }
    public RelayCommand UseSavedDeviceCommand { get; }
    public RelayCommand RemoveSavedDeviceCommand { get; }

    public bool IsRelayMode
    {
        get => _isRelayMode;
        set
        {
            if (SetProperty(ref _isRelayMode, value))
            {
                OnPropertyChanged(nameof(IsDirectMode));
                OnPropertyChanged(nameof(TargetLabel));
                OnPropertyChanged(nameof(TargetWatermark));
                Error = string.Empty;
            }
        }
    }

    public bool IsDirectMode
    {
        get => !_isRelayMode;
        set => IsRelayMode = !value;
    }

    public string TargetLabel => IsRelayMode ? "Remote device ID" : "Host address";

    public string TargetWatermark => IsRelayMode ? "9-digit ID, e.g. 123456789" : $"host or host:port, e.g. 192.168.1.20:{_getSettings().DirectPort}";

    public string Target
    {
        get => _target;
        set
        {
            if (SetProperty(ref _target, value))
            {
                Error = string.Empty;
            }
        }
    }

    public bool UsePassword
    {
        get => _usePassword;
        set
        {
            if (SetProperty(ref _usePassword, value))
            {
                OnPropertyChanged(nameof(UseCode));
                OnPropertyChanged(nameof(SecretWatermark));
                OnPropertyChanged(nameof(SecretMaskChar));
                OnPropertyChanged(nameof(AuthHint));
                Secret = string.Empty;
                Error = string.Empty;
            }
        }
    }

    public bool UseCode
    {
        get => !_usePassword;
        set => UsePassword = !value;
    }

    /// <summary>When enabled, the session is requested as view-only and all remote input/clipboard/file actions are disabled.</summary>
    public bool IsViewOnly
    {
        get => _isViewOnly;
        set
        {
            if (SetProperty(ref _isViewOnly, value))
            {
                Error = string.Empty;
            }
        }
    }

    public string SecretWatermark => UsePassword ? "Unattended password" : "XXXX-XXXX";

    public char SecretMaskChar => UsePassword ? '\u25CF' : '\0';

    public string AuthHint => UsePassword
        ? "Password access only works if unattended access is enabled on the remote PC."
        : "The current 8-character code shown on the remote PC. It changes every 5 minutes and after each session.";

    public string Secret
    {
        get => _secret;
        set
        {
            if (SetProperty(ref _secret, value))
            {
                Error = string.Empty;
            }
        }
    }

    public string ControllerName
    {
        get => _controllerName;
        set => SetProperty(ref _controllerName, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(IsNotBusy));
            }
        }
    }

    public bool IsNotBusy => !IsBusy;

    public string Error
    {
        get => _error;
        private set
        {
            if (SetProperty(ref _error, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(Error);

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public ObservableCollection<SavedDeviceRow> SavedDevices { get; } = [];

    public bool HasSavedDevices => SavedDevices.Count > 0;

    public void RefreshSavedDevices()
    {
        SavedDevices.Clear();
        var settings = _getSettings();
        foreach (var device in settings.SavedDevices.OrderByDescending(d => d.LastConnectedUtc))
        {
            var isDirect = string.Equals(device.Mode, "direct", StringComparison.OrdinalIgnoreCase);
            var target = isDirect ? device.DirectAddress ?? string.Empty : device.DeviceId;
            if (string.IsNullOrWhiteSpace(target))
            {
                continue;
            }

            SavedDevices.Add(new SavedDeviceRow
            {
                Name = string.IsNullOrWhiteSpace(device.Name) ? target : device.Name,
                Target = target,
                Mode = isDirect ? "direct" : "relay",
                ModeLabel = isDirect ? "Direct" : "Relay",
                LastUsedText = device.LastConnectedUtc.ToLocalTime().ToString("MMM d, HH:mm"),
            });
        }

        OnPropertyChanged(nameof(HasSavedDevices));
    }

    /// <summary>Called when hosting settings are applied so the controller name reflects any changes.</summary>
    public void SyncFromSettings()
    {
        var effective = _getSettings().EffectiveControllerName;
        if (string.IsNullOrWhiteSpace(ControllerName))
        {
            ControllerName = effective;
        }

        OnPropertyChanged(nameof(TargetWatermark));
    }

    public void PrefillDirect(string address)
    {
        IsRelayMode = false;
        Target = address;
        Secret = string.Empty;
        Error = string.Empty;
    }

    private void UseSavedDevice(SavedDeviceRow row)
    {
        IsRelayMode = row.Mode == "relay";
        Target = row.Target;
        Error = string.Empty;
    }

    private void RemoveSavedDevice(SavedDeviceRow row)
    {
        var settings = _getSettings();
        settings.SavedDevices.RemoveAll(d =>
            (row.Mode == "direct"
                ? string.Equals(d.Mode, "direct", StringComparison.OrdinalIgnoreCase) && d.DirectAddress == row.Target
                : !string.Equals(d.Mode, "direct", StringComparison.OrdinalIgnoreCase) && d.DeviceId == row.Target));
        _saveSettings();
        RefreshSavedDevices();
    }

    private async Task ConnectAsync()
    {
        if (IsBusy)
        {
            return;
        }

        Error = string.Empty;
        var settings = _getSettings();
        var target = (Target ?? string.Empty).Trim();
        var secret = (Secret ?? string.Empty).Trim();

        if (IsRelayMode)
        {
            var digits = new string(target.Where(char.IsDigit).ToArray());
            if (digits.Length == 9 && target.All(c => char.IsDigit(c) || char.IsWhiteSpace(c) || c == '-'))
            {
                target = digits;
            }

            if (!AppSettings.IsValidDeviceId(target))
            {
                Error = "Enter the remote device's 9-digit ID (for example 123 456 789).";
                return;
            }
        }
        else
        {
            if (!EndpointParser.TryParseDirectAddress(target, settings.DirectPort, out var host, out var port))
            {
                Error = $"Enter a valid host address or host:port, for example 192.168.1.20:{settings.DirectPort}.";
                return;
            }

            target = $"{host}:{port}";
        }

        if (secret.Length == 0)
        {
            Error = UsePassword ? "Enter the unattended password." : "Enter the 8-character security code shown on the remote PC.";
            return;
        }

        var controllerName = string.IsNullOrWhiteSpace(ControllerName) ? settings.EffectiveControllerName : ControllerName.Trim();
        var request = new ControllerConnectRequest
        {
            Mode = IsRelayMode ? ConnectionMode.Relay : ConnectionMode.Direct,
            Target = target,
            Secret = secret,
            AuthMode = UsePassword ? ControlTypes.AuthPassword : ControlTypes.AuthCode,
            ControllerName = controllerName,
            ViewOnly = IsViewOnly,
            RelayUrl = settings.RelayUrl,
            DirectPort = settings.DirectPort,
        };

        IsBusy = true;
        StatusText = IsRelayMode
            ? "Finding the device on the relay and negotiating encryption…"
            : $"Connecting to {target} and negotiating encryption…";
        var controller = new ControllerService();
        try
        {
            var result = await controller.ConnectAsync(request);
            if (!result.Success || result.Info is null)
            {
                await controller.DisposeAsync();
                Error = result.ErrorMessage ?? "The connection could not be established.";
                StatusText = string.Empty;
                return;
            }

            Target = target;
            Secret = string.Empty;
            SaveSuccessfulDevice(request, result.Info);
            StatusText = "Connected.";
            _onConnected(controller, result.Info, request);
        }
        catch (OperationCanceledException)
        {
            await controller.DisposeAsync();
            Error = "The connection was cancelled.";
            StatusText = string.Empty;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void SaveSuccessfulDevice(ControllerConnectRequest request, ControllerSessionInfo info)
    {
        var settings = _getSettings();
        var mode = request.Mode == ConnectionMode.Direct ? "direct" : "relay";
        var target = request.Target;

        settings.SavedDevices.RemoveAll(d =>
            string.Equals(d.Mode, mode, StringComparison.OrdinalIgnoreCase) &&
            (mode == "direct" ? d.DirectAddress == target : d.DeviceId == target));

        settings.SavedDevices.Insert(0, new SavedDevice
        {
            DeviceId = mode == "relay" ? target : string.Empty,
            DirectAddress = mode == "direct" ? target : null,
            Name = info.HostName,
            Mode = mode,
            LastConnectedUtc = DateTime.UtcNow,
        });

        if (settings.SavedDevices.Count > 12)
        {
            settings.SavedDevices.RemoveRange(12, settings.SavedDevices.Count - 12);
        }

        _saveSettings();
        RefreshSavedDevices();
    }
}
