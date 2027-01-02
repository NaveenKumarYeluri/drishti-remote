using System.Collections.ObjectModel;
using Avalonia.Threading;
using DrishtiRemote.App.Services;
using DrishtiRemote.Core.Net;
using DrishtiRemote.Core.Platform;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Services;
using DrishtiRemote.Core.Storage;

namespace DrishtiRemote.App.ViewModels;

public sealed class HomeViewModel : ObservableObject
{
    private static readonly IClipboardAccess Clipboard = AppPlatform.CreateClipboard();

    private readonly HostService _host;
    private readonly Action _goToConnect;
    private readonly Action<DiscoveredDevice> _connectToLanDevice;
    private readonly Action<bool> _setAllowIncoming;
    private readonly Action<ActiveHostSession> _openChat;
    private readonly DispatcherTimer _timer;
    private readonly object _noticeGate = new();

    private bool _syncing;
    private bool _allowIncoming = true;
    private string _deviceId = string.Empty;
    private string _securityCode = string.Empty;
    private DateTimeOffset _codeExpiresAtUtc;
    private string _codeExpiresText = string.Empty;
    private bool _relayDisabled;
    private bool _relayConnecting;
    private bool _relayOnline;
    private bool _relayError;
    private bool _canCheckRelay;
    private string _relayStateText = "Relay off";
    private string _relayDetail = string.Empty;
    private bool _directOnline;
    private bool _directDisabledOrError;
    private string _directStateText = "Direct off";
    private string _directDetail = string.Empty;
    private bool _lanOnline;
    private string _lanStateText = "LAN off";
    private string _lanDetail = string.Empty;
    private bool _unattendedEnabled;
    private string _unattendedText = "Approval required for every connection.";
    private string _notice = string.Empty;
    private bool _hasActiveSessions;
    private string _activeSessionsSummary = string.Empty;
    private bool _isSendingFile;
    private volatile bool _isFileSendPaused;
    private Guid _fileSendSessionId;
    private string _fileSendTargetName = string.Empty;
    private int _fileSendTotal;
    private int _currentFileSendIndex = -1;
    private FileTransferProgress? _lastFileSendProgress;
    private List<string>? _retryFilePaths;
    private Guid _retrySessionId;
    private CancellationTokenSource? _fileSendCts;
    private bool _hasFileSendProgress;
    private double _fileSendProgressPercent;
    private string _fileSendProgressText = string.Empty;
    private int _directPort = AppSettings.DefaultDirectPort;
    private int _addressRefreshTicks;
    private bool _isManagedExternally;
    private string? _relayUrl;
    private string _displayName = string.Empty;
    private readonly object _collectionGate = new();

    public HomeViewModel(
        HostService host,
        Action goToConnect,
        Action<DiscoveredDevice> connectToLanDevice,
        Action<bool> setAllowIncoming,
        Action<ActiveHostSession> openChat)
    {
        _host = host;
        _goToConnect = goToConnect;
        _connectToLanDevice = connectToLanDevice;
        _setAllowIncoming = setAllowIncoming;
        _openChat = openChat;

        CopyDeviceIdCommand = new RelayCommand(CopyDeviceId);
        CopyCodeCommand = new RelayCommand(CopyCode);
        RefreshCodeCommand = new RelayCommand(RefreshCode);
        CheckRelayCommand = new RelayCommand(() => _host.CheckRelay(), () => CanCheckRelay);
        CopyLocalDirectAddressCommand = new RelayCommand(p =>
        {
            if (p is string address && !string.IsNullOrWhiteSpace(address) && CopyToClipboard(address))
            {
                Notice = $"Direct address {address} copied to clipboard.";
            }
        });
        EndAllSessionsCommand = new RelayCommand(() => _host.DisconnectAllSessions(), () => HasActiveSessions);
        GoToConnectCommand = new RelayCommand(() => _goToConnect());
        ConnectToLanDeviceCommand = new RelayCommand(p =>
        {
            if (p is DiscoveredDevice device)
            {
                _connectToLanDevice(device);
            }
        });
        OpenChatCommand = new RelayCommand(p =>
        {
            if (p is ActiveHostSession session)
            {
                _openChat(session);
            }
        });

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => OnTimerTick();
        _timer.Start();
    }

    public RelayCommand CopyDeviceIdCommand { get; }
    public RelayCommand CopyCodeCommand { get; }
    public RelayCommand RefreshCodeCommand { get; }
    public RelayCommand CheckRelayCommand { get; }
    public RelayCommand CopyLocalDirectAddressCommand { get; }
    public RelayCommand EndAllSessionsCommand { get; }
    public RelayCommand GoToConnectCommand { get; }
    public RelayCommand ConnectToLanDeviceCommand { get; }
    public RelayCommand OpenChatCommand { get; }

    public string DeviceId
    {
        get => _deviceId;
        private set
        {
            if (SetProperty(ref _deviceId, value))
            {
                OnPropertyChanged(nameof(FormattedDeviceId));
                OnPropertyChanged(nameof(CanShowQr));
            }
        }
    }

    /// <summary>Device ID grouped as 3-3-3 for easier reading.</summary>
    public string FormattedDeviceId => DeviceId.Length == 9
        ? $"{DeviceId[..3]} {DeviceId[3..6]} {DeviceId[6..]}"
        : DeviceId;

    public string SecurityCode
    {
        get => _securityCode;
        private set => SetProperty(ref _securityCode, value);
    }

    public string CodeExpiresText
    {
        get => _codeExpiresText;
        private set => SetProperty(ref _codeExpiresText, value);
    }

    public bool AllowIncoming
    {
        get => _allowIncoming;
        set
        {
            if (SetProperty(ref _allowIncoming, value))
            {
                OnPropertyChanged(nameof(IsPaused));
                if (!_syncing)
                {
                    _setAllowIncoming(value);
                }
            }
        }
    }

    public bool IsPaused => !AllowIncoming;

    public bool RelayDisabled
    {
        get => _relayDisabled;
        private set => SetProperty(ref _relayDisabled, value);
    }

    public bool RelayConnecting
    {
        get => _relayConnecting;
        private set => SetProperty(ref _relayConnecting, value);
    }

    public bool RelayOnline
    {
        get => _relayOnline;
        private set => SetProperty(ref _relayOnline, value);
    }

    public bool RelayError
    {
        get => _relayError;
        private set => SetProperty(ref _relayError, value);
    }

    public string RelayStateText
    {
        get => _relayStateText;
        private set => SetProperty(ref _relayStateText, value);
    }

    public string RelayDetail
    {
        get => _relayDetail;
        private set => SetProperty(ref _relayDetail, value);
    }

    /// <summary>Shows the manual "Check relay" button when a relay connection can be attempted.</summary>
    public bool CanCheckRelay
    {
        get => _canCheckRelay;
        private set
        {
            if (SetProperty(ref _canCheckRelay, value))
            {
                CheckRelayCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool DirectOnline
    {
        get => _directOnline;
        private set => SetProperty(ref _directOnline, value);
    }

    public bool DirectProblem
    {
        get => _directDisabledOrError;
        private set => SetProperty(ref _directDisabledOrError, value);
    }

    public string DirectStateText
    {
        get => _directStateText;
        private set => SetProperty(ref _directStateText, value);
    }

    public string DirectDetail
    {
        get => _directDetail;
        private set => SetProperty(ref _directDetail, value);
    }

    public bool LanOnline
    {
        get => _lanOnline;
        private set => SetProperty(ref _lanOnline, value);
    }

    public string LanStateText
    {
        get => _lanStateText;
        private set => SetProperty(ref _lanStateText, value);
    }

    public string LanDetail
    {
        get => _lanDetail;
        private set => SetProperty(ref _lanDetail, value);
    }

    public bool UnattendedEnabled
    {
        get => _unattendedEnabled;
        private set => SetProperty(ref _unattendedEnabled, value);
    }

    public string UnattendedText
    {
        get => _unattendedText;
        private set => SetProperty(ref _unattendedText, value);
    }

    public string Notice
    {
        get => _notice;
        private set
        {
            if (SetProperty(ref _notice, value))
            {
                OnPropertyChanged(nameof(HasNotice));
            }
        }
    }

    public bool HasNotice => !string.IsNullOrEmpty(Notice);

    /// <summary>Shows a transient Home notice (e.g. an incoming chat message while no chat window is focused).</summary>
    public void ShowNotice(string message)
    {
        if (!string.IsNullOrWhiteSpace(message))
        {
            Notice = message;
        }
    }

    public void ClearNotice() => Notice = string.Empty;

    public ObservableCollection<ActiveHostSession> ActiveSessions { get; } = [];

    public bool HasActiveSessions
    {
        get => _hasActiveSessions;
        private set => SetProperty(ref _hasActiveSessions, value);
    }

    public bool IsSendingFile
    {
        get => Volatile.Read(ref _isSendingFile);
        private set
        {
            if (Volatile.Read(ref _isSendingFile) == value)
            {
                return;
            }

            Volatile.Write(ref _isSendingFile, value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanSendFiles));
            OnPropertyChanged(nameof(CanPauseFileSend));
            OnPropertyChanged(nameof(CanCancelFileSend));
            OnPropertyChanged(nameof(CanRetryFileSend));
            OnPropertyChanged(nameof(CanDismissFileSend));
        }
    }

    public bool CanSendFiles => !IsSendingFile && ActiveSessions.Any(s => s.CanOfferFiles);

    public bool CanPauseFileSend => IsSendingFile;

    public bool CanCancelFileSend => IsSendingFile;

    public bool IsFileSendPaused => _isFileSendPaused;

    public string PauseFileSendButtonText => _isFileSendPaused ? "Resume send" : "Pause send";

    public bool CanRetryFileSend =>
        !IsSendingFile && _retryFilePaths is { Count: > 0 } && ActiveSessions.Any(s => s.Id == _retrySessionId);

    public bool CanDismissFileSend => !IsSendingFile && _retryFilePaths is { Count: > 0 };

    public bool HasFileSendProgress => _hasFileSendProgress;

    public double FileSendProgressPercent => _fileSendProgressPercent;

    public string FileSendProgressPercentText => $"{_fileSendProgressPercent:0}%";

    public string FileSendProgressText => _fileSendProgressText;

    public string ActiveSessionsSummary
    {
        get => _activeSessionsSummary;
        private set => SetProperty(ref _activeSessionsSummary, value);
    }

    /// <summary>True when hosting is handled by the Windows service or a headless host in this session.</summary>
    public bool IsManagedExternally
    {
        get => _isManagedExternally;
        private set
        {
            if (SetProperty(ref _isManagedExternally, value))
            {
                OnPropertyChanged(nameof(ExternalHostMessage));
                OnPropertyChanged(nameof(CanShowQr));
                UpdateCountdown();
            }
        }
    }

    public string ExternalHostMessage =>
        "Hosting is managed by the Windows service or a headless Drishti host in this Windows session. " +
        "This window only edits settings; changes are picked up automatically by the external host. " +
        "Security codes, live sessions, and relay status are available from that host, not this window.";

    public void SetExternalHostState(bool active) => IsManagedExternally = active;

    public ObservableCollection<DiscoveredDevice> LanDevices { get; } = [];

    public bool HasLanDevices => LanDevices.Count > 0;

    public bool NoLanDevices => LanDevices.Count == 0;

    /// <summary>Local "ip:port" direct endpoints other devices on the same network can connect to.</summary>
    public ObservableCollection<string> LocalDirectAddresses { get; } = [];

    public bool HasLocalDirectAddresses => DirectOnline && LocalDirectAddresses.Count > 0;

    public bool CanShowQr => !IsManagedExternally && (AppSettings.IsValidDeviceId(DeviceId) || HasLocalDirectAddresses);

    /// <summary>Builds pairing metadata for the QR dialog or copy-paste sharing. Never includes unattended passwords.</summary>
    public PairingInfo BuildPairingInfo(bool includeCode)
    {
        var firstDirect = HasLocalDirectAddresses ? LocalDirectAddresses[0] : null;
        return new PairingInfo
        {
            DeviceId = AppSettings.IsValidDeviceId(DeviceId) ? DeviceId : null,
            Name = string.IsNullOrWhiteSpace(_displayName) ? null : _displayName,
            RelayUrl = string.IsNullOrWhiteSpace(_relayUrl) ? null : _relayUrl,
            DirectAddress = firstDirect,
            Code = includeCode ? SecurityCode : null,
        };
    }

    /// <summary>Builds a <c>drishti-pair://v1</c> link, or null when no valid device ID or direct address is available.</summary>
    public string? BuildPairingLink(bool includeCode)
    {
        try
        {
            return PairingLink.Build(BuildPairingInfo(includeCode), includeCode);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    public bool CopyPairingLink(bool includeCode)
    {
        var link = BuildPairingLink(includeCode);
        if (link is null)
        {
            Notice = "No device ID or direct address is ready to share yet.";
            return false;
        }

        if (CopyToClipboard(link))
        {
            Notice = includeCode
                ? "Pairing link (including one-time code) copied to clipboard."
                : "Pairing link copied to clipboard.";
            return true;
        }

        return false;
    }

    /// <summary>Updates every host-derived property. Must be called on the UI thread.</summary>
    public void Refresh(HostStatus status, bool allowIncoming, bool unattendedEnabled, string? relayUrl = null)
    {
        _syncing = true;
        try
        {
            _relayUrl = string.IsNullOrWhiteSpace(relayUrl) ? null : relayUrl.Trim();
            _displayName = status.DisplayName ?? string.Empty;
            DeviceId = status.DeviceId;
            SecurityCode = status.SecurityCode;
            _codeExpiresAtUtc = status.SecurityCodeExpiresAtUtc;
            UpdateCountdown();
            AllowIncoming = allowIncoming;
        }
        finally
        {
            _syncing = false;
        }

        // Relay chip
        RelayDisabled = false;
        RelayConnecting = false;
        RelayOnline = false;
        RelayError = false;
        switch (status.RelayState)
        {
            case RelayConnectionState.Online:
                RelayOnline = true;
                RelayStateText = "Relay online";
                break;
            case RelayConnectionState.Connecting:
                RelayConnecting = true;
                RelayStateText = "Relay connecting";
                break;
            case RelayConnectionState.Error:
                RelayError = true;
                RelayStateText = "Relay error";
                break;
            default:
                RelayDisabled = true;
                RelayStateText = "Relay off";
                break;
        }

        RelayDetail = status.RelayState switch
        {
            RelayConnectionState.Online => "Other devices can reach this PC from anywhere using its ID.",
            RelayConnectionState.Connecting => string.IsNullOrWhiteSpace(status.RelayMessage) ? "Contacting the relay server…" : status.RelayMessage!,
            RelayConnectionState.Error => status.RelayMessage ?? "The relay reported an error.",
            _ => status.Running && allowIncoming
                ? "Relay disabled in Settings. Only direct and LAN connections are accepted."
                : "Relay is not active.",
        };
        CanCheckRelay = status.CanCheckRelay;

        // Direct listener chip
        _directPort = status.DirectPort;
        if (status.DirectListening)
        {
            DirectOnline = true;
            DirectProblem = false;
            DirectStateText = "Direct ready";
            DirectDetail = $"Listening for direct connections on TCP port {status.DirectPort}.";
        }
        else if (!string.IsNullOrEmpty(status.DirectError))
        {
            DirectOnline = false;
            DirectProblem = true;
            DirectStateText = "Direct error";
            DirectDetail = status.DirectError!;
        }
        else
        {
            DirectOnline = false;
            DirectProblem = true;
            DirectStateText = "Direct off";
            DirectDetail = "Direct TCP listener is disabled in Settings.";
        }

        RefreshLocalAddresses();

        // LAN discovery chip
        if (status.LanDiscoveryActive)
        {
            LanOnline = true;
            LanStateText = "LAN discovery on";
            LanDetail = "Nearby Drishti Remote devices on this network are listed below.";
        }
        else
        {
            LanOnline = false;
            LanStateText = "LAN discovery off";
            LanDetail = "LAN discovery is disabled in Settings.";
        }

        UnattendedEnabled = unattendedEnabled;
        UnattendedText = unattendedEnabled
            ? "Unattended access is ON — the saved password allows connections without approval."
            : "Every connection needs the one-time code and your approval.";

        SyncCollection(ActiveSessions, status.Sessions);
        HasActiveSessions = ActiveSessions.Count > 0;
        OnPropertyChanged(nameof(CanSendFiles));
        OnPropertyChanged(nameof(CanRetryFileSend));
        OnPropertyChanged(nameof(CanDismissFileSend));
        ActiveSessionsSummary = ActiveSessions.Count == 1
            ? $"{ActiveSessions[0].ControllerName} connected via {ActiveSessions[0].TransportLabel.ToLowerInvariant()}"
            : $"{ActiveSessions.Count} remote sessions active";

        SyncCollection(LanDevices, status.LanDevices);
        OnPropertyChanged(nameof(HasLanDevices));
        OnPropertyChanged(nameof(NoLanDevices));
        EndAllSessionsCommand.RaiseCanExecuteChanged();
    }

    private void SyncCollection<T>(ObservableCollection<T> target, IReadOnlyList<T> source)
    {
        lock (_collectionGate)
        {
            // Rebuild only when the sequence actually differs so the UI does not flicker on every tick.
            if (target.Count == source.Count)
            {
                var same = true;
                for (var i = 0; i < source.Count; i++)
                {
                    if (!EqualityComparer<T>.Default.Equals(target[i], source[i]))
                    {
                        same = false;
                        break;
                    }
                }

                if (same)
                {
                    return;
                }
            }

            target.Clear();
            foreach (var item in source)
            {
                target.Add(item);
            }
        }
    }

    /// <summary>Shows a file-send error in the Home notice area.</summary>
    public void ShowFileError(string message)
    {
        if (!IsSendingFile)
        {
            Notice = $"File not sent: {message}";
        }
    }

    /// <summary>
    /// Sends one or more local files to the controller session. The controller gets an accept
    /// prompt per file; queued files start only after the previous transfer finishes.
    /// </summary>
    public async Task SendFilesAsync(Guid sessionId, IReadOnlyList<string> localPaths)
    {
        if (IsSendingFile || localPaths.Count == 0)
        {
            return;
        }

        var session = ActiveSessions.FirstOrDefault(s => s.Id == sessionId);
        if (session?.ViewOnly == true)
        {
            Notice = "File transfer is unavailable in view-only sessions.";
            return;
        }

        var targetName = session?.ControllerName ?? "the remote PC";
        _retryFilePaths = null;
        _isFileSendPaused = false;
        _fileSendSessionId = sessionId;
        _fileSendTargetName = targetName;
        _fileSendTotal = localPaths.Count;
        _currentFileSendIndex = 0;
        _lastFileSendProgress = null;
        IsSendingFile = true;
        OnPropertyChanged(nameof(IsFileSendPaused));
        OnPropertyChanged(nameof(PauseFileSendButtonText));
        OnPropertyChanged(nameof(CanRetryFileSend));
        OnPropertyChanged(nameof(CanDismissFileSend));
        ClearFileSendProgress();
        using var cts = new CancellationTokenSource();
        _fileSendCts = cts;
        var sent = 0;
        var failures = 0;
        var lastError = string.Empty;
        var unsent = new List<string>();
        try
        {
            for (var i = 0; i < localPaths.Count; i++)
            {
                if (cts.IsCancellationRequested || !ActiveSessions.Any(s => s.Id == sessionId))
                {
                    if (!cts.IsCancellationRequested)
                    {
                        failures++;
                        lastError = "the session ended";
                    }

                    for (var j = i; j < localPaths.Count; j++)
                    {
                        unsent.Add(localPaths[j]);
                    }

                    break;
                }

                _currentFileSendIndex = i;
                var localPath = localPaths[i];
                var displayName = Path.GetFileName(localPath);
                var ordinal = i + 1;
                var initialNotice = localPaths.Count == 1
                    ? $"Sending {displayName} to {targetName}…"
                    : $"Sending {displayName} ({ordinal}/{localPaths.Count}) to {targetName}…";
                Notice = initialNotice;
                SetFileSendProgress(0, initialNotice);

                var fileIndex = i;
                var progress = new Progress<FileTransferProgress>(p => Dispatcher.UIThread.Post(() =>
                {
                    lock (_noticeGate)
                    {
                        if (IsSendingFile && _currentFileSendIndex == fileIndex)
                        {
                            _lastFileSendProgress = p;
                            if (!_isFileSendPaused)
                            {
                                var verb = p.Resumed ? "Resuming" : "Sending";
                                var text = FormatFileProgress(verb, p.FileName, p, targetName, fileIndex + 1, localPaths.Count);
                                Notice = text;
                                SetFileSendProgress(p.Percent, text);
                            }
                            else
                            {
                                SetFileSendProgress(p.Percent, Notice);
                            }
                        }
                    }
                }));

                var result = await _host.SendFileAsync(sessionId, localPath, progress, cts.Token);
                if (result.Success)
                {
                    sent++;
                }
                else
                {
                    failures++;
                    lastError = $"{displayName}: {result.ErrorMessage}";
                    unsent.Add(localPath);
                    if (cts.IsCancellationRequested || !ActiveSessions.Any(s => s.Id == sessionId))
                    {
                        for (var j = i + 1; j < localPaths.Count; j++)
                        {
                            unsent.Add(localPaths[j]);
                        }

                        break;
                    }
                }
            }
        }
        finally
        {
            if (ReferenceEquals(_fileSendCts, cts))
            {
                _fileSendCts = null;
            }

            _retryFilePaths = unsent.Count > 0 ? unsent : null;
            _retrySessionId = sessionId;
            _currentFileSendIndex = -1;
            _fileSendTotal = 0;
            _lastFileSendProgress = null;
            _isFileSendPaused = false;
            IsSendingFile = false;
            OnPropertyChanged(nameof(IsFileSendPaused));
            OnPropertyChanged(nameof(PauseFileSendButtonText));
            OnPropertyChanged(nameof(CanRetryFileSend));
            OnPropertyChanged(nameof(CanDismissFileSend));
            ClearFileSendProgress();
        }

        lock (_noticeGate)
        {
            if (cts.IsCancellationRequested)
            {
                Notice = sent > 0
                    ? $"File send canceled after {sent} of {localPaths.Count} files."
                    : "File send canceled.";
            }
            else if (failures == 0 && sent == localPaths.Count)
            {
                Notice = sent == 1
                    ? $"File sent to {targetName}."
                    : $"Sent {sent} files to {targetName}.";
            }
            else if (sent == 0)
            {
                Notice = $"File not sent: {lastError}";
            }
            else
            {
                Notice = $"Sent {sent} of {localPaths.Count} files to {targetName}; {failures} failed.";
            }
        }
    }

    /// <summary>Cancels the active host-to-controller file send and any queued files.</summary>
    public void CancelFileSend() => _fileSendCts?.Cancel();

    /// <summary>Dismisses the Retry send action and clears its canceled/failed notice.</summary>
    public void DismissFileSend()
    {
        if (IsSendingFile)
        {
            return;
        }

        _retryFilePaths = null;
        Notice = string.Empty;
        OnPropertyChanged(nameof(CanRetryFileSend));
        OnPropertyChanged(nameof(CanDismissFileSend));
    }

    private void SetFileSendProgress(double percent, string text)
    {
        _hasFileSendProgress = true;
        _fileSendProgressPercent = Math.Clamp(percent, 0, 100);
        _fileSendProgressText = text ?? string.Empty;
        OnPropertyChanged(nameof(HasFileSendProgress));
        OnPropertyChanged(nameof(FileSendProgressPercent));
        OnPropertyChanged(nameof(FileSendProgressPercentText));
        OnPropertyChanged(nameof(FileSendProgressText));
    }

    private void ClearFileSendProgress()
    {
        if (!_hasFileSendProgress &&
            _fileSendProgressPercent == 0 &&
            _fileSendProgressText.Length == 0)
        {
            return;
        }

        _hasFileSendProgress = false;
        _fileSendProgressPercent = 0;
        _fileSendProgressText = string.Empty;
        OnPropertyChanged(nameof(HasFileSendProgress));
        OnPropertyChanged(nameof(FileSendProgressPercent));
        OnPropertyChanged(nameof(FileSendProgressPercentText));
        OnPropertyChanged(nameof(FileSendProgressText));
    }

    /// <summary>Pauses or resumes the active host-to-controller file send between chunks.</summary>
    public void ToggleFileSendPause()
    {
        if (!IsSendingFile)
        {
            return;
        }

        var paused = !_isFileSendPaused;
        if (!_host.SetFileSendPaused(_fileSendSessionId, paused))
        {
            return;
        }

        _isFileSendPaused = paused;
        OnPropertyChanged(nameof(IsFileSendPaused));
        OnPropertyChanged(nameof(PauseFileSendButtonText));
        lock (_noticeGate)
        {
            var progress = _lastFileSendProgress;
            if (progress is not null)
            {
                var verb = paused ? "Paused" : progress.Resumed ? "Resuming" : "Sending";
                var text = FormatFileProgress(
                    verb,
                    progress.FileName,
                    progress,
                    _fileSendTargetName,
                    Math.Max(1, _currentFileSendIndex + 1),
                    Math.Max(1, _fileSendTotal));
                Notice = text;
                SetFileSendProgress(progress.Percent, text);
            }
            else if (paused)
            {
                Notice = "File send paused.";
                SetFileSendProgress(0, Notice);
            }
        }
    }

    /// <summary>Retries the files that failed or were not sent to the last controller session.</summary>
    public async Task RetryFileSendAsync()
    {
        if (IsSendingFile || _retryFilePaths is not { Count: > 0 } || !CanRetryFileSend)
        {
            return;
        }

        var sessionId = _retrySessionId;
        var paths = _retryFilePaths.ToArray();
        await SendFilesAsync(sessionId, paths);
    }

    private static string FormatFileProgress(
        string verb,
        string fileName,
        FileTransferProgress progress,
        string targetName,
        int ordinal,
        int total)
    {
        var bytes = $"{SessionDiagnostics.FormatBytes(progress.BytesTransferred)} / {SessionDiagnostics.FormatBytes(progress.TotalBytes)}";
        return total <= 1
            ? $"{verb} {fileName} to {targetName} · {progress.Percent:0}% · {bytes}"
            : $"{verb} {fileName} ({ordinal}/{total}) to {targetName} · {progress.Percent:0}% · {bytes}";
    }

    private void OnTimerTick()
    {
        UpdateCountdown();
        if (++_addressRefreshTicks >= 5)
        {
            _addressRefreshTicks = 0;
            RefreshLocalAddresses();
        }
    }

    private void RefreshLocalAddresses()
    {
        var localAddresses = EndpointParser.GetLocalIPv4Addresses()
            .Concat(EndpointParser.GetLocalIPv6Addresses());
        var endpoints = EndpointParser.FormatDirectEndpoints(localAddresses, _directPort);
        SyncCollection(LocalDirectAddresses, endpoints);
        OnPropertyChanged(nameof(HasLocalDirectAddresses));
        OnPropertyChanged(nameof(CanShowQr));
    }

    private void UpdateCountdown()
    {
        if (IsManagedExternally)
        {
            CodeExpiresText = "Managed by the external host";
            return;
        }

        if (_codeExpiresAtUtc == default)
        {
            CodeExpiresText = string.Empty;
            return;
        }

        var remaining = _codeExpiresAtUtc - DateTimeOffset.UtcNow;
        if (remaining < TimeSpan.Zero)
        {
            remaining = TimeSpan.Zero;
        }

        var total = (int)Math.Ceiling(remaining.TotalSeconds);
        CodeExpiresText = total <= 0 ? "Rotating…" : $"New code in {total / 60}:{total % 60:00}";
    }

    private void CopyDeviceId()
    {
        if (CopyToClipboard(DeviceId))
        {
            Notice = "Device ID copied to clipboard.";
        }
    }

    private void CopyCode()
    {
        if (CopyToClipboard(SecurityCode))
        {
            Notice = "Security code copied to clipboard.";
        }
    }

    private void RefreshCode()
    {
        var code = _host.RotateCode();
        SecurityCode = code;
        Notice = "New security code generated. The previous code no longer works.";
    }

    private bool CopyToClipboard(string text)
    {
        try
        {
            if (Clipboard.SetText(text))
            {
                return true;
            }
        }
        catch
        {
            // Clipboard may be locked by another process.
        }

        Notice = "Could not access the clipboard. Try again.";
        return false;
    }
}
