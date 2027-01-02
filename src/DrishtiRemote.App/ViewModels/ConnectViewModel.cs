using System.Collections.ObjectModel;
using DrishtiRemote.Core.Net;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Security;
using DrishtiRemote.Core.Services;
using DrishtiRemote.Core.Storage;

namespace DrishtiRemote.App.ViewModels;

public sealed class SavedDeviceRow : ObservableObject
{
    private bool _isEditing;
    private string _editName = string.Empty;
    private string _editGroup = string.Empty;
    private string _editRelayUrl = string.Empty;
    private bool _editIsFavorite;
    private string _editError = string.Empty;

    public required string Name { get; init; }
    public required string Target { get; init; }
    public required string Mode { get; init; }
    public required string ModeLabel { get; init; }
    public required string LastUsedText { get; init; }
    public DateTime LastConnectedUtc { get; init; }
    public string Group { get; init; } = string.Empty;
    public string RelayUrl { get; init; } = string.Empty;
    public bool IsFavorite { get; init; }

    public string Glyph => Mode == "direct" ? "\uE7F4" : "\uE774";
    public string Subtitle => $"{Target} · {ModeLabel} · Last used {LastUsedText}";
    public bool HasGroup => !string.IsNullOrWhiteSpace(Group);
    public string GroupLabel => HasGroup ? Group : "Ungrouped";
    public bool HasRelayOverride => Mode == "relay" && !string.IsNullOrWhiteSpace(RelayUrl);
    public string RelayOverrideLabel => HasRelayOverride ? $"Relay: {RelayUrl}" : string.Empty;
    public string FavoriteGlyph => IsFavorite ? "\uE735" : "\uE734";
    public string FavoriteTooltip => IsFavorite ? "Remove from favorites" : "Add to favorites";
    public bool CanEditRelayUrl => Mode == "relay";

    public bool IsEditing
    {
        get => _isEditing;
        private set
        {
            if (SetProperty(ref _isEditing, value))
            {
                OnPropertyChanged(nameof(IsNotEditing));
            }
        }
    }

    public bool IsNotEditing => !IsEditing;

    public string EditName
    {
        get => _editName;
        set
        {
            if (SetProperty(ref _editName, value))
            {
                EditError = string.Empty;
            }
        }
    }

    public string EditGroup
    {
        get => _editGroup;
        set
        {
            if (SetProperty(ref _editGroup, value))
            {
                EditError = string.Empty;
            }
        }
    }

    public string EditRelayUrl
    {
        get => _editRelayUrl;
        set
        {
            if (SetProperty(ref _editRelayUrl, value))
            {
                EditError = string.Empty;
            }
        }
    }

    public bool EditIsFavorite
    {
        get => _editIsFavorite;
        set => SetProperty(ref _editIsFavorite, value);
    }

    public string EditError
    {
        get => _editError;
        private set
        {
            if (SetProperty(ref _editError, value))
            {
                OnPropertyChanged(nameof(HasEditError));
            }
        }
    }

    public bool HasEditError => !string.IsNullOrWhiteSpace(EditError);

    public void BeginEdit()
    {
        EditName = Name;
        EditGroup = Group;
        EditRelayUrl = RelayUrl;
        EditIsFavorite = IsFavorite;
        EditError = string.Empty;
        IsEditing = true;
    }

    public void CancelEdit()
    {
        EditError = string.Empty;
        IsEditing = false;
    }

    public void ShowEditError(string message) => EditError = message;
}

/// <summary>Group filter pill shown above the address book.</summary>
public sealed class SavedDeviceFilter : ObservableObject
{
    private bool _isSelected;

    public required string Value { get; init; }
    public required string Label { get; init; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class ConnectViewModel : ObservableObject
{
    public const string AllGroupFilter = "All";
    public const string FavoritesGroupFilter = "Favorites";
    public const string UngroupedGroupFilter = "Ungrouped";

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
    private string _savedDeviceSearch = string.Empty;
    private string _groupFilter = AllGroupFilter;
    private int _savedDeviceTotal;
    private string? _pairingRelayTarget;
    private string? _pairingRelayOverride;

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
        ToggleFavoriteSavedDeviceCommand = new RelayCommand(p =>
        {
            if (p is SavedDeviceRow row)
            {
                ToggleFavoriteSavedDevice(row);
            }
        });
        EditSavedDeviceCommand = new RelayCommand(p =>
        {
            if (p is SavedDeviceRow row)
            {
                BeginEditSavedDevice(row);
            }
        });
        SaveSavedDeviceCommand = new RelayCommand(p =>
        {
            if (p is SavedDeviceRow row)
            {
                SaveSavedDeviceEdit(row);
            }
        });
        CancelSavedDeviceCommand = new RelayCommand(p =>
        {
            if (p is SavedDeviceRow row)
            {
                row.CancelEdit();
            }
        });
        SetGroupFilterCommand = new RelayCommand(p =>
        {
            var value = p as string ?? (p as SavedDeviceFilter)?.Value;
            if (!string.IsNullOrWhiteSpace(value))
            {
                SetSavedDeviceGroupFilter(value);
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
    public RelayCommand ToggleFavoriteSavedDeviceCommand { get; }
    public RelayCommand EditSavedDeviceCommand { get; }
    public RelayCommand SaveSavedDeviceCommand { get; }
    public RelayCommand CancelSavedDeviceCommand { get; }
    public RelayCommand SetGroupFilterCommand { get; }

    public bool IsRelayMode
    {
        get => _isRelayMode;
        set
        {
            if (SetProperty(ref _isRelayMode, value))
            {
                if (!value)
                {
                    ClearPairingRelayOverride();
                }

                OnPropertyChanged(nameof(IsDirectMode));
                OnPropertyChanged(nameof(TargetLabel));
                OnPropertyChanged(nameof(TargetWatermark));
                OnPropertyChanged(nameof(RelayRouteHint));
                OnPropertyChanged(nameof(HasRelayRouteHint));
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
                var trimmed = (value ?? string.Empty).Trim();
                if (_pairingRelayTarget is not null &&
                    !string.Equals(trimmed, _pairingRelayTarget, StringComparison.Ordinal))
                {
                    ClearPairingRelayOverride();
                }

                Error = string.Empty;
                OnPropertyChanged(nameof(RelayRouteHint));
                OnPropertyChanged(nameof(HasRelayRouteHint));
            }
        }
    }

    /// <summary>Shown when a relay device ID has a saved or pairing-link relay server URL override.</summary>
    public string RelayRouteHint
    {
        get
        {
            if (!IsRelayMode)
            {
                return string.Empty;
            }

            var target = (_target ?? string.Empty).Trim();
            if (target.Length == 0)
            {
                return string.Empty;
            }

            if (_pairingRelayOverride is not null &&
                string.Equals(target, _pairingRelayTarget, StringComparison.Ordinal))
            {
                return $"Uses the relay from this pairing link: {_pairingRelayOverride}";
            }

            var saved = FindRelayOverride(_getSettings(), target);
            return saved is null ? string.Empty : $"Uses this device's saved relay: {saved}";
        }
    }

    public bool HasRelayRouteHint => RelayRouteHint.Length > 0;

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
            var next = UseCode ? OneTimeCode.FormatInput(value) : value ?? string.Empty;
            if (SetProperty(ref _secret, next))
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

    public ObservableCollection<SavedDeviceFilter> GroupFilters { get; } = [];

    public string SavedDeviceSearch
    {
        get => _savedDeviceSearch;
        set
        {
            if (SetProperty(ref _savedDeviceSearch, value ?? string.Empty))
            {
                RefreshSavedDevices();
            }
        }
    }

    public string SelectedGroupFilter => _groupFilter;

    public bool HasActiveSavedDeviceFilter =>
        !string.IsNullOrWhiteSpace(_savedDeviceSearch) ||
        !string.Equals(_groupFilter, AllGroupFilter, StringComparison.OrdinalIgnoreCase);

    public bool HasSavedDevices => _savedDeviceTotal > 0;

    public bool HasVisibleSavedDevices => SavedDevices.Count > 0;

    public bool ShowSavedDevicesEmpty => HasSavedDevices && !HasVisibleSavedDevices;

    public string SavedDevicesEmptyText => HasActiveSavedDeviceFilter
        ? "No saved devices match your search or filter."
        : "No saved devices yet. Connect to a computer once and it appears here.";

    public void RefreshSavedDevices()
    {
        SavedDevices.Clear();
        var settings = _getSettings();
        var entries = new List<SavedDeviceEntry>();
        foreach (var device in settings.SavedDevices)
        {
            if (device is null)
            {
                continue;
            }

            var isDirect = string.Equals(device.Mode, "direct", StringComparison.OrdinalIgnoreCase);
            var target = (isDirect ? device.DirectAddress : device.DeviceId)?.Trim() ?? string.Empty;
            if (target.Length == 0)
            {
                continue;
            }

            var name = string.IsNullOrWhiteSpace(device.Name) ? target : device.Name.Trim();
            entries.Add(new SavedDeviceEntry(device, isDirect ? "direct" : "relay", target, name));
        }

        _savedDeviceTotal = entries.Count;

        var groupNames = entries
            .Select(e => (e.Device.Group ?? string.Empty).Trim())
            .Where(g => g.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var hasUngrouped = entries.Any(e => string.IsNullOrWhiteSpace(e.Device.Group));
        if (!string.Equals(_groupFilter, AllGroupFilter, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(_groupFilter, FavoritesGroupFilter, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(_groupFilter, UngroupedGroupFilter, StringComparison.OrdinalIgnoreCase) &&
            !groupNames.Any(g => string.Equals(g, _groupFilter, StringComparison.OrdinalIgnoreCase)))
        {
            _groupFilter = AllGroupFilter;
        }

        GroupFilters.Clear();
        GroupFilters.Add(new SavedDeviceFilter
        {
            Value = AllGroupFilter,
            Label = "All",
            IsSelected = string.Equals(_groupFilter, AllGroupFilter, StringComparison.OrdinalIgnoreCase),
        });
        GroupFilters.Add(new SavedDeviceFilter
        {
            Value = FavoritesGroupFilter,
            Label = "Favorites",
            IsSelected = string.Equals(_groupFilter, FavoritesGroupFilter, StringComparison.OrdinalIgnoreCase),
        });
        foreach (var group in groupNames)
        {
            GroupFilters.Add(new SavedDeviceFilter
            {
                Value = group,
                Label = group,
                IsSelected = string.Equals(group, _groupFilter, StringComparison.OrdinalIgnoreCase),
            });
        }

        if (hasUngrouped)
        {
            GroupFilters.Add(new SavedDeviceFilter
            {
                Value = UngroupedGroupFilter,
                Label = "Ungrouped",
                IsSelected = string.Equals(_groupFilter, UngroupedGroupFilter, StringComparison.OrdinalIgnoreCase),
            });
        }

        IEnumerable<SavedDeviceEntry> filtered = entries;
        var search = (_savedDeviceSearch ?? string.Empty).Trim();
        if (search.Length > 0)
        {
            filtered = filtered.Where(e =>
                ContainsIgnoreCase(e.DisplayName, search) ||
                ContainsIgnoreCase(e.Target, search) ||
                ContainsIgnoreCase((e.Device.Group ?? string.Empty).Trim(), search) ||
                ContainsIgnoreCase((e.Device.RelayUrl ?? string.Empty).Trim(), search));
        }

        if (string.Equals(_groupFilter, FavoritesGroupFilter, StringComparison.OrdinalIgnoreCase))
        {
            filtered = filtered.Where(e => e.Device.IsFavorite);
        }
        else if (string.Equals(_groupFilter, UngroupedGroupFilter, StringComparison.OrdinalIgnoreCase))
        {
            filtered = filtered.Where(e => string.IsNullOrWhiteSpace(e.Device.Group));
        }
        else if (!string.Equals(_groupFilter, AllGroupFilter, StringComparison.OrdinalIgnoreCase))
        {
            filtered = filtered.Where(e =>
                string.Equals((e.Device.Group ?? string.Empty).Trim(), _groupFilter, StringComparison.OrdinalIgnoreCase));
        }

        var rows = filtered
            .OrderByDescending(e => e.Device.IsFavorite)
            .ThenBy(e => string.IsNullOrWhiteSpace(e.Device.Group) ? 1 : 0)
            .ThenBy(e => (e.Device.Group ?? string.Empty).Trim(), StringComparer.OrdinalIgnoreCase)
            .ThenByDescending(e => e.Device.LastConnectedUtc)
            .ThenBy(e => e.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(e => new SavedDeviceRow
            {
                Name = e.DisplayName,
                Target = e.Target,
                Mode = e.Mode,
                ModeLabel = e.Mode == "direct" ? "Direct" : "Relay",
                LastUsedText = e.Device.LastConnectedUtc.ToLocalTime().ToString("MMM d, HH:mm"),
                LastConnectedUtc = e.Device.LastConnectedUtc,
                Group = (e.Device.Group ?? string.Empty).Trim(),
                RelayUrl = (e.Device.RelayUrl ?? string.Empty).Trim(),
                IsFavorite = e.Device.IsFavorite,
            })
            .ToList();

        foreach (var row in rows)
        {
            SavedDevices.Add(row);
        }

        OnPropertyChanged(nameof(SelectedGroupFilter));
        OnPropertyChanged(nameof(HasActiveSavedDeviceFilter));
        OnPropertyChanged(nameof(HasSavedDevices));
        OnPropertyChanged(nameof(HasVisibleSavedDevices));
        OnPropertyChanged(nameof(ShowSavedDevicesEmpty));
        OnPropertyChanged(nameof(SavedDevicesEmptyText));
        OnPropertyChanged(nameof(RelayRouteHint));
        OnPropertyChanged(nameof(HasRelayRouteHint));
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
        ClearPairingRelayOverride();
        IsRelayMode = false;
        Target = address;
        Secret = string.Empty;
        Error = string.Empty;
    }

    /// <summary>
    /// Parses a <c>drishti-pair://v1?...</c> pairing link and populates the Connect form.
    /// Does not modify global settings or start a connection automatically.
    /// </summary>
    public bool ApplyPairingLink(string? raw)
    {
        if (!PairingLink.TryParse(raw, out var info) || info is null)
        {
            Error = "Clipboard does not contain a valid drishti-pair://v1 pairing link.";
            StatusText = string.Empty;
            return false;
        }

        ClearPairingRelayOverride();
        var settings = _getSettings();
        if (!string.IsNullOrEmpty(info.DeviceId))
        {
            IsRelayMode = true;
            Target = info.DeviceId;
            if (!string.IsNullOrWhiteSpace(info.RelayUrl) &&
                !string.Equals(info.RelayUrl.TrimEnd('/'), (settings.RelayUrl ?? string.Empty).TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            {
                _pairingRelayTarget = info.DeviceId;
                _pairingRelayOverride = info.RelayUrl;
                OnPropertyChanged(nameof(RelayRouteHint));
                OnPropertyChanged(nameof(HasRelayRouteHint));
            }
        }
        else if (!string.IsNullOrEmpty(info.DirectAddress))
        {
            IsRelayMode = false;
            Target = info.DirectAddress;
        }

        if (!string.IsNullOrEmpty(info.Code))
        {
            UsePassword = false;
            Secret = OneTimeCode.Format(info.Code);
        }
        else
        {
            Secret = string.Empty;
        }

        Error = string.Empty;
        var label = !string.IsNullOrWhiteSpace(info.Name) ? info.Name : Target;
        StatusText = !string.IsNullOrEmpty(info.Code)
            ? $"Pairing link loaded for {label} (one-time code filled)."
            : $"Pairing link loaded for {label}. Enter the one-time code or password to connect.";
        return true;
    }

    private void ClearPairingRelayOverride()
    {
        _pairingRelayTarget = null;
        _pairingRelayOverride = null;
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
        settings.SavedDevices.RemoveAll(d => MatchesSavedDevice(d, row.Mode, row.Target));
        _saveSettings();
        RefreshSavedDevices();
    }

    private void ToggleFavoriteSavedDevice(SavedDeviceRow row)
    {
        var device = FindSavedDevice(_getSettings(), row);
        if (device is null)
        {
            RefreshSavedDevices();
            return;
        }

        device.IsFavorite = !device.IsFavorite;
        _saveSettings();
        RefreshSavedDevices();
    }

    private void BeginEditSavedDevice(SavedDeviceRow row)
    {
        foreach (var existing in SavedDevices)
        {
            if (!ReferenceEquals(existing, row))
            {
                existing.CancelEdit();
            }
        }

        row.BeginEdit();
    }

    private void SaveSavedDeviceEdit(SavedDeviceRow row)
    {
        var device = FindSavedDevice(_getSettings(), row);
        if (device is null)
        {
            RefreshSavedDevices();
            return;
        }

        var name = (row.EditName ?? string.Empty).Trim();
        if (name.Length > AppSettings.MaxSavedDeviceNameLength)
        {
            row.ShowEditError($"Name must be {AppSettings.MaxSavedDeviceNameLength} characters or fewer.");
            return;
        }

        var group = (row.EditGroup ?? string.Empty).Trim();
        if (group.Length > AppSettings.MaxSavedDeviceGroupLength)
        {
            row.ShowEditError($"Group must be {AppSettings.MaxSavedDeviceGroupLength} characters or fewer.");
            return;
        }

        string? relayUrl = null;
        if (row.Mode == "relay")
        {
            var input = (row.EditRelayUrl ?? string.Empty).Trim();
            if (input.Length > 0)
            {
                if (!EndpointParser.TryNormalizeRelayUrl(input, out var parsed) || parsed is null)
                {
                    row.ShowEditError("Relay URL is not valid. Use a ws:// or wss:// address, for example ws://relay.example.com.");
                    return;
                }

                relayUrl = parsed.ToString().TrimEnd('/');
            }
        }

        device.Name = name;
        device.Group = group;
        device.IsFavorite = row.EditIsFavorite;
        if (row.Mode == "relay")
        {
            device.RelayUrl = relayUrl;
        }

        _saveSettings();
        RefreshSavedDevices();
    }

    private void SetSavedDeviceGroupFilter(string value)
    {
        _groupFilter = value;
        RefreshSavedDevices();
    }

    private static SavedDevice? FindSavedDevice(AppSettings settings, SavedDeviceRow row) =>
        settings.SavedDevices.FirstOrDefault(d => MatchesSavedDevice(d, row.Mode, row.Target));

    private static bool MatchesSavedDevice(SavedDevice device, string mode, string target)
    {
        var isDirect = string.Equals(device.Mode, "direct", StringComparison.OrdinalIgnoreCase);
        var deviceMode = isDirect ? "direct" : "relay";
        var deviceTarget = (isDirect ? device.DirectAddress : device.DeviceId)?.Trim() ?? string.Empty;
        return string.Equals(deviceMode, mode, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(deviceTarget, target, StringComparison.Ordinal);
    }

    private static bool ContainsIgnoreCase(string? source, string term) =>
        !string.IsNullOrEmpty(source) && source.Contains(term, StringComparison.OrdinalIgnoreCase);

    private static string? FindRelayOverride(AppSettings settings, string target)
    {
        var saved = settings.SavedDevices.FirstOrDefault(d =>
            !string.Equals(d.Mode, "direct", StringComparison.OrdinalIgnoreCase) &&
            string.Equals((d.DeviceId ?? string.Empty).Trim(), target, StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(d.RelayUrl));
        return saved?.RelayUrl?.Trim();
    }

    private string ResolveRelayUrl(AppSettings settings, string target)
    {
        if (_pairingRelayOverride is not null &&
            string.Equals(target, _pairingRelayTarget, StringComparison.Ordinal))
        {
            return _pairingRelayOverride;
        }

        return FindRelayOverride(settings, target) ?? settings.RelayUrl;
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
            RelayUrl = IsRelayMode ? ResolveRelayUrl(settings, target) : settings.RelayUrl,
            ProxyUrl = settings.ProxyUrl,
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
            ClearPairingRelayOverride();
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
        var existing = settings.SavedDevices.FirstOrDefault(d => MatchesSavedDevice(d, mode, target));
        settings.SavedDevices.RemoveAll(d => MatchesSavedDevice(d, mode, target));

        var hostName = (info.HostName ?? string.Empty).Trim();
        if (hostName.Length > AppSettings.MaxSavedDeviceNameLength)
        {
            hostName = hostName[..AppSettings.MaxSavedDeviceNameLength];
        }

        var name = existing is not null && !string.IsNullOrWhiteSpace(existing.Name)
            ? existing.Name.Trim()
            : hostName;

        string? relayUrl = null;
        if (mode == "relay")
        {
            if (!string.IsNullOrWhiteSpace(existing?.RelayUrl))
            {
                relayUrl = existing!.RelayUrl!.Trim();
            }
            else if (!string.Equals(request.RelayUrl, settings.RelayUrl, StringComparison.OrdinalIgnoreCase))
            {
                relayUrl = request.RelayUrl?.Trim();
            }
        }

        settings.SavedDevices.Insert(0, new SavedDevice
        {
            DeviceId = mode == "relay" ? target : string.Empty,
            DirectAddress = mode == "direct" ? target : null,
            Name = name,
            Mode = mode,
            RelayUrl = relayUrl,
            Group = existing?.Group?.Trim() ?? string.Empty,
            IsFavorite = existing?.IsFavorite ?? false,
            LastConnectedUtc = DateTime.UtcNow,
        });

        if (settings.SavedDevices.Count > AppSettings.MaxSavedDevices)
        {
            settings.SavedDevices.RemoveRange(AppSettings.MaxSavedDevices, settings.SavedDevices.Count - AppSettings.MaxSavedDevices);
        }

        _saveSettings();
        RefreshSavedDevices();
    }

    private sealed record SavedDeviceEntry(SavedDevice Device, string Mode, string Target, string DisplayName);
}
