using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using DrishtiRemote.App.Services;
using DrishtiRemote.Core.Platform;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Security;
using DrishtiRemote.Core.Services;
using DrishtiRemote.Core.Storage;
using DrishtiRemote.Core.Transport;

namespace DrishtiRemote.App.ViewModels;

public sealed class DisplayChoice
{
    public int Index { get; init; }
    public string Label { get; init; } = string.Empty;
}

/// <summary>One file sent or received in this viewer session, shown in the right-side history pane.</summary>
public sealed class FileTransferHistoryItem
{
    public required string Direction { get; init; }
    public required string FileName { get; init; }
    public required string Status { get; init; }
    public string Detail { get; init; } = string.Empty;
    public DateTimeOffset TimestampUtc { get; init; } = DateTimeOffset.UtcNow;

    public string Headline => $"{Direction} {FileName}";
    public string TimeText => TimestampUtc.ToLocalTime().ToString("HH:mm");
    public string DetailText => string.IsNullOrWhiteSpace(Detail)
        ? $"{Status} \u00B7 {TimeText}"
        : $"{Status} \u00B7 {Detail} \u00B7 {TimeText}";
}

public sealed record StreamPreset(string Name, int Quality, int MaxFps, double Scale);

/// <summary>Result of one viewer reconnect attempt, including whether authentication needs a new secret.</summary>
public sealed record ReconnectAttemptResult(bool Success, string? ErrorMessage = null, bool AuthenticationFailed = false)
{
    public static ReconnectAttemptResult Ok { get; } = new(true);

    public static ReconnectAttemptResult Fail(string message, bool authenticationFailed = false) =>
        new(false, message, authenticationFailed);
}

/// <summary>
/// Drives one viewer window: decodes incoming JPEG frames on a background thread, keeps
/// latency/clipboard timers, and forwards mouse/keyboard/text input to the host.
/// </summary>
public sealed class ViewerViewModel : ObservableObject, IAsyncDisposable
{
    private const int MaxClipboardCharsToSend = 512 * 1024;

    private static readonly IClipboardAccess SystemClipboard = AppPlatform.CreateClipboard();

    private static readonly StreamPreset[] StreamPresets =
    [
        new("Balanced", 72, 18, 1.0),
        new("High quality", 90, 24, 1.0),
        new("Text & office", 82, 10, 1.0),
        new("Low bandwidth", 45, 10, 0.75),
    ];

    private readonly ControllerService _controller;
    private ControllerSessionInfo _info;
    private readonly AppSettings _settings;
    private readonly Action<SessionHistoryEntry> _recordHistory;
    private readonly IClipboardAccess _clipboard;
    private readonly string _recordingsDirectory;
    private readonly IAudioPlayback _audioPlayback;
    private readonly Func<string?, Task<ReconnectAttemptResult>>? _reconnectAction;
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;

    private readonly DispatcherTimer _statsTimer;
    private readonly DispatcherTimer _pingTimer;
    private readonly DispatcherTimer _clipboardTimer;
    private readonly DispatcherTimer _noticeTimer;
    private readonly object _frameLock = new();
    private readonly object _noticeGate = new();
    private readonly object _recordingLock = new();
    private readonly object _audioGate = new();

    private volatile SessionRecorder? _recorder;
    private volatile bool _isRecording;
    private int _recordingBusy;
    private Task? _recordingStopTask;
    private string _recordingPath = string.Empty;
    private volatile bool _recordingLimitReached;
    private bool _audioStarted;
    private bool _audioStartFailed;
    private bool _isAudioMuted;

    private VideoFramePacket? _pendingFrame;
    private bool _decodeRunning;
    private Bitmap? _videoSource;
    private int _disposed;
    private int _historyRecorded;
    private int _framesThisSecond;
    private int _fps;
    private long _framesReceived;
    private long _bytesReceived;
    private int _pingMs;
    private int _pingCounter;
    private int _pendingPingId = -1;
    private long _pingSentAtTicks;
    private string? _lastClipboardSignature;
    private long? _lastClipboardChangeToken;
    private string? _appliedFromHostSignature;
    private long _clipboardAppliedTick;
    private bool _clipboardFilesSyncing;
    private bool _initializing = true;
    private bool _isConnected = true;
    private bool _isReconnecting;
    private bool _needsReconnectSecret;
    private string _reconnectSecretInput = string.Empty;
    private bool _showOverlay;
    private string _overlayTitle = string.Empty;
    private string _overlayMessage = string.Empty;
    private bool _isFullscreen;
    private string _statsText = "Waiting for video…";
    private string _noticeText = string.Empty;
    private string? _selectedPreset;
    private DisplayChoice? _selectedDisplay;
    private double _lastMoveNx = double.NaN;
    private double _lastMoveNy = double.NaN;
    private volatile bool _isSendingFile;
    private volatile bool _isFileSendPaused;
    private CancellationTokenSource? _fileSendCts;
    private volatile int _currentFileSendIndex = -1;
    private int _fileSendTotal;
    private FileTransferProgress? _lastFileSendProgress;
    private List<string>? _lastFailedFileSendPaths;
    private HostFileOffer? _incomingFileOffer;
    private string _incomingFileOfferText = string.Empty;
    private volatile bool _autoAcceptHostFileOffers;
    private bool _isFilePanelOpen;
    private bool _isSidePanelPinned;
    private bool _hasOutgoingFileProgress;
    private double _outgoingFileProgressPercent;
    private string _outgoingFileProgressText = string.Empty;
    private bool _hasIncomingFileProgress;
    private double _incomingFileProgressPercent;
    private string _incomingFileProgressText = string.Empty;
    private string _incomingHostFileDisplayName = string.Empty;
    private long _incomingHostFileTotalBytes;
    private bool _incomingHostFileWasResumed;
    private int _incomingHostFileEventVersion;
    private bool _isChatOpen;
    private string _transportLabel = string.Empty;
    private string _chatInput = string.Empty;
    private string _chatStatusText = string.Empty;
    private int _chatUnreadCount;

    public ViewerViewModel(
        ControllerService controller,
        ControllerSessionInfo info,
        AppSettings settings,
        Action<SessionHistoryEntry> recordHistory,
        Func<string?, Task<ReconnectAttemptResult>>? reconnectAction = null)
        : this(controller, info, settings, recordHistory, SystemClipboard, reconnectAction: reconnectAction)
    {
    }

    internal ViewerViewModel(
        ControllerService controller,
        ControllerSessionInfo info,
        AppSettings settings,
        Action<SessionHistoryEntry> recordHistory,
        IClipboardAccess clipboard,
        string? recordingsDirectory = null,
        IAudioPlayback? audioPlayback = null,
        Func<string?, Task<ReconnectAttemptResult>>? reconnectAction = null)
    {
        _controller = controller;
        _info = info;
        _settings = settings;
        _recordHistory = recordHistory;
        _clipboard = clipboard;
        _recordingsDirectory = string.IsNullOrWhiteSpace(recordingsDirectory)
            ? SessionRecordingConstants.DefaultRecordingsDirectory
            : recordingsDirectory.Trim();
        _audioPlayback = audioPlayback ?? AppPlatform.CreateAudioPlayback();
        _reconnectAction = reconnectAction;

        HostName = info.HostName;
        _transportLabel = info.TransportKind == TransportKind.DirectUdp
            ? "Direct P2P connection"
            : info.Mode == ConnectionMode.Direct ? "Direct connection" : "Relay connection";
        AuthLabel = info.AuthMode == ControlTypes.AuthPassword ? "Unattended password" : "One-time code";

        for (var i = 0; i < info.Displays.Count; i++)
        {
            var display = info.Displays[i];
            var name = display.Primary ? "Primary display" : $"Display {i + 1}";
            Displays.Add(new DisplayChoice
            {
                Index = display.Index,
                Label = $"{name} · {display.Width}×{display.Height}",
            });
        }

        if (Displays.Count == 0)
        {
            Displays.Add(new DisplayChoice { Index = 0, Label = "Primary display" });
        }

        _selectedDisplay = Displays[0];
        _initializing = false;

        controller.VideoFrameReceived += OnFrame;
        controller.ControlReceived += OnControl;
        controller.DisplaysChanged += OnDisplaysChanged;
        controller.ClipboardReceived += OnClipboard;
        controller.ClipboardImageReceived += OnClipboardImage;
        controller.ClipboardFilesReceived += OnClipboardFiles;
        controller.HostFileOffered += OnHostFileOffered;
        controller.HostFileProgress += OnHostFileProgress;
        controller.HostFileCompleted += OnHostFileCompleted;
        controller.ChatMessageReceived += OnChatMessage;
        controller.AudioReceived += OnAudio;
        controller.TransportChanged += OnTransportChanged;
        controller.Closed += OnClosed;

        SendChatCommand = new AsyncRelayCommand(SendChatAsync, () => CanSendChat);
        ToggleRecordingCommand = new AsyncRelayCommand(ToggleRecordingAsync, () => CanRecord);
        ToggleAudioMuteCommand = new RelayCommand(ToggleAudioMute, () => IsAudioSupported);

        _statsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _statsTimer.Tick += (_, _) => OnStatsTick();
        _pingTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _pingTimer.Tick += (_, _) => SendPing();
        _clipboardTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _clipboardTimer.Tick += (_, _) => PollLocalClipboard();
        _noticeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _noticeTimer.Tick += (_, _) =>
        {
            _noticeTimer.Stop();
            NoticeText = string.Empty;
        };
    }

    public string HostName { get; }

    public string TransportLabel
    {
        get => _transportLabel;
        private set
        {
            if (SetProperty(ref _transportLabel, value))
            {
                OnPropertyChanged(nameof(HeaderSubtitle));
            }
        }
    }

    public string AuthLabel { get; }
    public bool IsViewOnly => _info.ViewOnly;
    public string WindowTitle => IsViewOnly ? $"Drishti Remote — {HostName} (view only)" : $"Drishti Remote — {HostName}";
    public string HeaderTitle => HostName;
    public string HeaderSubtitle => $"{TransportLabel} · {AuthLabel}{(IsViewOnly ? " · View only" : string.Empty)}";

    public ObservableCollection<DisplayChoice> Displays { get; } = [];

    public IReadOnlyList<string> PresetNames { get; } = StreamPresets.Select(p => p.Name).ToArray();

    public bool HasMultipleDisplays => Displays.Count > 1;

    public int FrameWidth { get; private set; }

    public int FrameHeight { get; private set; }

    public Bitmap? VideoSource
    {
        get => _videoSource;
        private set => SetProperty(ref _videoSource, value);
    }

    public DisplayChoice? SelectedDisplay
    {
        get => _selectedDisplay;
        set
        {
            if (value is null || !SetProperty(ref _selectedDisplay, value))
            {
                return;
            }

            if (!_initializing && IsConnected)
            {
                _ = _controller.SelectDisplayAsync(value.Index);
                _lastMoveNx = double.NaN;
                _lastMoveNy = double.NaN;
            }
        }
    }

    public string? SelectedPreset
    {
        get => _selectedPreset;
        set
        {
            if (!SetProperty(ref _selectedPreset, value) || value is null || _initializing || !IsConnected)
            {
                return;
            }

            var preset = StreamPresets.FirstOrDefault(p => p.Name == value);
            if (preset is not null)
            {
                _ = _controller.SetStreamAsync(preset.Quality, preset.MaxFps, preset.Scale);
            }
        }
    }

    public event Action? CloseRequested;

    public bool IsConnected
    {
        get => _isConnected;
        private set
        {
            if (SetProperty(ref _isConnected, value))
            {
                OnPropertyChanged(nameof(CanSendFile));
                OnPropertyChanged(nameof(CanSendChat));
                OnPropertyChanged(nameof(CanRecord));
                OnPropertyChanged(nameof(HasReconnectAction));
                OnPropertyChanged(nameof(CanReconnect));
                OnPropertyChanged(nameof(ReconnectButtonText));
                OnPropertyChanged(nameof(CanRetryFileSend));
                SendChatCommand?.RaiseCanExecuteChanged();
                ToggleRecordingCommand?.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasReconnectAction => _reconnectAction is not null;

    public bool CanReconnect => _reconnectAction is not null && !IsConnected && !_isReconnecting;

    public bool IsReconnecting => _isReconnecting;

    public string ReconnectButtonText => _isReconnecting ? "Reconnecting…" : "Reconnect";

    /// <summary>True after a reconnect fails authentication; the overlay asks for the current code or password.</summary>
    public bool HasReconnectSecretPrompt => _needsReconnectSecret;

    public bool UsesReconnectCode => _needsReconnectSecret && _info.AuthMode != ControlTypes.AuthPassword;

    public bool IsReconnectSecretPassword => _needsReconnectSecret && _info.AuthMode == ControlTypes.AuthPassword;

    public string ReconnectSecretPromptText => _info.AuthMode == ControlTypes.AuthPassword
        ? "Enter the current unattended password to reconnect."
        : "Enter the current one-time code to reconnect. The previous code changes after a session.";

    public string ReconnectSecretInput
    {
        get => _reconnectSecretInput;
        set
        {
            var normalized = _info.AuthMode == ControlTypes.AuthPassword
                ? (value ?? string.Empty)
                : OneTimeCode.FormatInput(value);
            SetProperty(ref _reconnectSecretInput, normalized);
        }
    }

    public bool SupportsFileTransfer => _info.SupportsFileTransfer;

    public bool IsSendingFile => _isSendingFile;

    public bool CanSendFile => IsConnected && SupportsFileTransfer && !IsViewOnly && !_isSendingFile;

    public bool CanCancelFileSend => _isSendingFile;

    public bool CanPauseFileSend => _isSendingFile;

    public bool IsFileSendPaused => _isFileSendPaused;

    public string PauseFileSendButtonText => _isFileSendPaused ? "Resume send" : "Pause send";

    public bool CanDismissFileSend =>
        !_isSendingFile && _lastFailedFileSendPaths is { Count: > 0 };

    public bool CanRetryFileSend =>
        IsConnected && SupportsFileTransfer && !IsViewOnly && !_isSendingFile &&
        _lastFailedFileSendPaths is { Count: > 0 };

    public bool IsAudioSupported => _info.SupportsAudio;

    public RelayCommand ToggleAudioMuteCommand { get; }

    public bool IsAudioMuted => _isAudioMuted;

    public string AudioButtonText => _isAudioMuted ? "Unmute" : "Mute";

    public string AudioButtonToolTip => _isAudioMuted ? "Unmute the remote PC's system audio" : "Mute the remote PC's system audio";

    public AsyncRelayCommand ToggleRecordingCommand { get; }

    public bool IsRecording => _isRecording;

    public bool CanRecord => IsConnected && Volatile.Read(ref _recordingBusy) == 0;

    public string RecordingButtonText => _isRecording ? "Stop recording" : "Record";

    public string RecordingIndicatorText => _isRecording
        ? $"REC {FormatRecordingTime(_recorder?.Elapsed ?? TimeSpan.Zero)}"
        : string.Empty;

    /// <summary>Path of the active recording, or the most recent one after stopping.</summary>
    public string RecordingPath => _recordingPath;

    /// <summary>Path of the most recently saved recording.</summary>
    public string LastRecordingPath { get; private set; } = string.Empty;

    internal int RecordedFrameCount => _recorder?.FrameCount ?? 0;

    public bool ShowOverlay
    {
        get => _showOverlay;
        private set
        {
            if (SetProperty(ref _showOverlay, value))
            {
                OnPropertyChanged(nameof(IsVideoVisible));
            }
        }
    }

    public bool IsVideoVisible => !ShowOverlay;

    public string OverlayTitle
    {
        get => _overlayTitle;
        private set => SetProperty(ref _overlayTitle, value);
    }

    public string OverlayMessage
    {
        get => _overlayMessage;
        private set => SetProperty(ref _overlayMessage, value);
    }

    public bool IsFullscreen
    {
        get => _isFullscreen;
        set
        {
            if (SetProperty(ref _isFullscreen, value))
            {
                OnPropertyChanged(nameof(IsToolbarVisible));
                OnPropertyChanged(nameof(IsChatPanelVisible));
                OnPropertyChanged(nameof(IsFilePanelVisible));
                OnPropertyChanged(nameof(IsSidePanelVisible));
                if (IsChatPanelVisible)
                {
                    ClearChatUnread();
                }
            }
        }
    }

    public bool IsToolbarVisible => !IsFullscreen;

    public ObservableCollection<ChatDisplayLine> ChatLines { get; } = [];

    public AsyncRelayCommand SendChatCommand { get; }

    public string ChatTitle => $"Chat with {HostName}";

    public bool IsChatOpen
    {
        get => _isChatOpen;
        private set
        {
            if (SetProperty(ref _isChatOpen, value))
            {
                if (value && _isFilePanelOpen)
                {
                    _isFilePanelOpen = false;
                    OnPropertyChanged(nameof(IsFilePanelOpen));
                    OnPropertyChanged(nameof(IsFilePanelVisible));
                }

                OnPropertyChanged(nameof(IsChatPanelVisible));
                OnPropertyChanged(nameof(IsSidePanelVisible));
                OnPropertyChanged(nameof(SidePanelTitle));
                if (IsChatPanelVisible)
                {
                    ClearChatUnread();
                }
            }
        }
    }

    public bool IsChatPanelVisible => _isChatOpen && !IsFullscreen;

    /// <summary>True while the right-side Files &amp; shared-files history tab is selected.</summary>
    public bool IsFilePanelOpen
    {
        get => _isFilePanelOpen;
        private set
        {
            if (SetProperty(ref _isFilePanelOpen, value))
            {
                if (value && _isChatOpen)
                {
                    _isChatOpen = false;
                    OnPropertyChanged(nameof(IsChatOpen));
                    OnPropertyChanged(nameof(IsChatPanelVisible));
                }

                OnPropertyChanged(nameof(IsFilePanelVisible));
                OnPropertyChanged(nameof(IsSidePanelVisible));
                OnPropertyChanged(nameof(SidePanelTitle));
            }
        }
    }

    public bool IsFilePanelVisible => _isFilePanelOpen && !IsFullscreen;

    public bool IsSidePanelVisible => (_isChatOpen || _isFilePanelOpen) && !IsFullscreen;

    /// <summary>When pinned, the right-side pane stays open while interacting with the remote screen.</summary>
    public bool IsSidePanelPinned
    {
        get => _isSidePanelPinned;
        set
        {
            if (SetProperty(ref _isSidePanelPinned, value))
            {
                OnPropertyChanged(nameof(SidePanelPinText));
            }
        }
    }

    public string SidePanelPinText => _isSidePanelPinned ? "Unpin" : "Pin";

    public string SidePanelTitle => IsFilePanelOpen ? "Files & shared history" : ChatTitle;

    public string FilesButtonText => FileHistory.Count > 0 ? $"Files ({FileHistory.Count})" : "Files";

    public ObservableCollection<FileTransferHistoryItem> FileHistory { get; } = [];

    public bool HasFileHistory => FileHistory.Count > 0;

    public bool NoFileHistory => FileHistory.Count == 0;

    public bool HasOutgoingFileProgress => _hasOutgoingFileProgress;

    public double OutgoingFileProgressPercent => _outgoingFileProgressPercent;

    public string OutgoingFileProgressPercentText => $"{_outgoingFileProgressPercent:0}%";

    public string OutgoingFileProgressText => _outgoingFileProgressText;

    public bool HasIncomingFileProgress => _hasIncomingFileProgress;

    public double IncomingFileProgressPercent => _incomingFileProgressPercent;

    public string IncomingFileProgressPercentText => $"{_incomingFileProgressPercent:0}%";

    public string IncomingFileProgressText => _incomingFileProgressText;

    public bool HasAnyFileProgress => _hasOutgoingFileProgress || _hasIncomingFileProgress;

    public bool HasChatLines => ChatLines.Count > 0;

    public bool NoChatLines => ChatLines.Count == 0;

    public int ChatUnreadCount => _chatUnreadCount;

    public bool HasUnreadChat => _chatUnreadCount > 0;

    public string ChatButtonText => _chatUnreadCount > 0 ? $"Chat ({_chatUnreadCount})" : "Chat";

    public string ChatInput
    {
        get => _chatInput;
        set
        {
            if (SetProperty(ref _chatInput, value))
            {
                if (!string.IsNullOrEmpty(ChatStatusText))
                {
                    ChatStatusText = string.Empty;
                }

                OnPropertyChanged(nameof(CanSendChat));
                SendChatCommand?.RaiseCanExecuteChanged();
            }
        }
    }

    public bool CanSendChat => IsConnected && !string.IsNullOrWhiteSpace(_chatInput);

    public string ChatStatusText
    {
        get => _chatStatusText;
        private set
        {
            if (SetProperty(ref _chatStatusText, value))
            {
                OnPropertyChanged(nameof(HasChatStatus));
            }
        }
    }

    public bool HasChatStatus => !string.IsNullOrEmpty(_chatStatusText);

    public string StatsText
    {
        get => _statsText;
        private set => SetProperty(ref _statsText, value);
    }

    public string NoticeText
    {
        get => _noticeText;
        private set
        {
            if (SetProperty(ref _noticeText, value))
            {
                OnPropertyChanged(nameof(HasNotice));
            }
        }
    }

    public bool HasNotice => !string.IsNullOrEmpty(NoticeText);

    public bool HasIncomingFileOffer => _incomingFileOffer is not null;

    public string IncomingFileOfferText => _incomingFileOfferText;

    /// <summary>When checked, future regular host file offers in this session are accepted automatically.</summary>
    public bool AutoAcceptIncomingFileForSession
    {
        get => _autoAcceptHostFileOffers;
        set
        {
            if (_autoAcceptHostFileOffers == value)
            {
                return;
            }

            _autoAcceptHostFileOffers = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Starts timers and sends the initial stream/clipboard/ping requests. Call on the UI thread.</summary>
    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (!IsViewOnly)
        {
            // Snapshot the local clipboard so connecting does not immediately overwrite the host's clipboard.
            _lastClipboardChangeToken = _clipboard.ChangeToken;
            _lastClipboardSignature = ClipboardRules.Read(_clipboard)?.Signature;
        }

        _statsTimer.Start();
        _pingTimer.Start();
        if (!IsViewOnly)
        {
            _clipboardTimer.Start();
        }

        SendPing();
        _ = _controller.SetStreamAsync(_settings.DefaultJpegQuality, _settings.DefaultMaxFps, _settings.DefaultScale);
        if (!IsViewOnly && _info.SupportsClipboard)
        {
            _ = _controller.RequestClipboardAsync();
        }
    }

    /// <summary>Runs one clipboard poll synchronously (used by tests; the timer calls this from the UI loop).</summary>
    internal void PollClipboardNow() => PollLocalClipboard();

    public void SendMouseMove(double nx, double ny)
    {
        if (!IsConnected || IsViewOnly)
        {
            return;
        }

        if (!double.IsNaN(_lastMoveNx) && Math.Abs(nx - _lastMoveNx) < 0.0004 && Math.Abs(ny - _lastMoveNy) < 0.0004)
        {
            return;
        }

        _lastMoveNx = nx;
        _lastMoveNy = ny;
        _ = _controller.MouseMoveAsync(nx, ny);
    }

    public void SendMouseButton(string button, bool down, double nx, double ny)
    {
        if (!IsConnected || IsViewOnly)
        {
            return;
        }

        _lastMoveNx = double.NaN;
        _lastMoveNy = double.NaN;
        _ = _controller.MouseButtonAsync(button, down, nx, ny);
    }

    public void SendMouseWheel(int delta)
    {
        if (!IsConnected || IsViewOnly || delta == 0)
        {
            return;
        }

        _ = _controller.MouseWheelAsync(delta);
    }

    public void SendKey(int virtualKey, bool down, bool extended)
    {
        if (!IsConnected || IsViewOnly)
        {
            return;
        }

        _ = _controller.KeyAsync(virtualKey, down, extended);
    }

    public void SendText(string text)
    {
        if (!IsConnected || IsViewOnly || string.IsNullOrEmpty(text))
        {
            return;
        }

        _ = _controller.TextAsync(text);
    }

    public void ToggleChat() => IsChatOpen = !IsChatOpen;

    public void ToggleFilesPanel() => IsFilePanelOpen = !IsFilePanelOpen;

    public void OpenChatPanel() => IsChatOpen = true;

    public void OpenFilesPanel() => IsFilePanelOpen = true;

    public void CloseChat() => IsChatOpen = false;

    public void CloseSidePanel()
    {
        IsChatOpen = false;
        IsFilePanelOpen = false;
    }

    public void ToggleSidePanelPin() => IsSidePanelPinned = !IsSidePanelPinned;

    /// <summary>Hides an unpinned side pane when focus moves to the remote screen. Returns true if it closed.</summary>
    public bool HideSidePanelIfUnpinned()
    {
        if (IsSidePanelPinned || (!_isChatOpen && !_isFilePanelOpen))
        {
            return false;
        }

        CloseSidePanel();
        return true;
    }

    /// <summary>Validates and sends the draft chat message over the encrypted control channel.</summary>
    public async Task SendChatAsync()
    {
        if (!IsConnected || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (!ChatRules.TryNormalize(ChatInput, out var normalized, out var error))
        {
            ChatStatusText = error ?? "Enter a message to send.";
            return;
        }

        ChatStatusText = string.Empty;
        var result = await _controller.SendChatAsync(normalized);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (result.Success)
        {
            AppendChatLine(fromHost: false, normalized, DateTimeOffset.UtcNow);
            ChatInput = string.Empty;
        }
        else
        {
            ChatStatusText = result.ErrorMessage ?? "Message not sent.";
        }
    }

    private void AppendChatLine(bool fromHost, string text, DateTimeOffset timestamp)
    {
        ChatLines.Add(new ChatDisplayLine
        {
            Author = fromHost ? HostName : "You",
            Text = text,
            TimeText = timestamp.ToLocalTime().ToString("HH:mm"),
            IsOutgoing = !fromHost,
        });
        while (ChatLines.Count > ChatRules.MaxHistoryEntries)
        {
            ChatLines.RemoveAt(0);
        }

        OnPropertyChanged(nameof(HasChatLines));
        OnPropertyChanged(nameof(NoChatLines));
    }

    private void NotifyChatUnreadChanged()
    {
        OnPropertyChanged(nameof(ChatUnreadCount));
        OnPropertyChanged(nameof(HasUnreadChat));
        OnPropertyChanged(nameof(ChatButtonText));
    }

    private void ClearChatUnread()
    {
        if (_chatUnreadCount == 0)
        {
            return;
        }

        _chatUnreadCount = 0;
        NotifyChatUnreadChanged();
    }

    private void OnChatMessage(ChatMessage message)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            AppendChatLine(fromHost: true, message.Text, message.ReceivedAtUtc);
            if (IsChatPanelVisible)
            {
                ClearChatUnread();
            }
            else
            {
                _chatUnreadCount++;
                NotifyChatUnreadChanged();
                ShowTransientNotice($"New chat message from {HostName}.");
            }
        });
    }

    public async Task DisconnectAsync()
    {
        StopTimers();
        RecordHistory("disconnected");
        await _controller.DisconnectAsync();
    }

    /// <summary>
    /// Attempts to reconnect to the same host using the in-memory connection request (no stored
    /// password/code). If authentication fails, the overlay asks for the current one-time code or
    /// unattended password and retries with that in-memory secret only. Invokes
    /// <see cref="CloseRequested"/> after a new viewer is opened; on failure the overlay explains why.
    /// </summary>
    public async Task ReconnectAsync()
    {
        if (IsConnected || _isReconnecting || _reconnectAction is null)
        {
            return;
        }

        string? suppliedSecret = null;
        if (_needsReconnectSecret)
        {
            suppliedSecret = (ReconnectSecretInput ?? string.Empty).Trim();
            if (suppliedSecret.Length == 0)
            {
                OverlayMessage = _info.AuthMode == ControlTypes.AuthPassword
                    ? "Enter the current unattended password to reconnect."
                    : "Enter the current one-time code to reconnect.";
                return;
            }
        }

        _isReconnecting = true;
        OnPropertyChanged(nameof(IsReconnecting));
        OnPropertyChanged(nameof(CanReconnect));
        OnPropertyChanged(nameof(ReconnectButtonText));
        ReconnectAttemptResult result;
        try
        {
            result = await _reconnectAction(suppliedSecret);
            if (result is null)
            {
                result = ReconnectAttemptResult.Ok;
            }
        }
        catch (Exception ex)
        {
            result = ReconnectAttemptResult.Fail(ex.Message);
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _isReconnecting = false;
        OnPropertyChanged(nameof(IsReconnecting));
        OnPropertyChanged(nameof(CanReconnect));
        OnPropertyChanged(nameof(ReconnectButtonText));
        if (result.Success)
        {
            CloseRequested?.Invoke();
        }
        else if (result.AuthenticationFailed)
        {
            if (!_needsReconnectSecret)
            {
                _needsReconnectSecret = true;
                OnPropertyChanged(nameof(HasReconnectSecretPrompt));
                OnPropertyChanged(nameof(UsesReconnectCode));
                OnPropertyChanged(nameof(IsReconnectSecretPassword));
                OnPropertyChanged(nameof(ReconnectSecretPromptText));
            }

            ReconnectSecretInput = string.Empty;
            OverlayMessage = _info.AuthMode == ControlTypes.AuthPassword
                ? "Reconnect failed: authentication failed. Enter the current unattended password."
                : "Reconnect failed: authentication failed. Enter the current one-time code.";
        }
        else
        {
            OverlayMessage = $"Reconnect failed: {result.ErrorMessage ?? "The connection could not be established."}";
        }
    }

    /// <summary>Sends a local file to the host and shows progress/completion in the viewer notice toast.</summary>
    public Task SendFileAsync(string localPath) => SendFilesAsync([localPath]);

    /// <summary>
    /// Sends one or more local files to the host sequentially. The host accepts one transfer at a
    /// time, so queued files start only after the previous one completes. Cancelling stops the
    /// current transfer and leaves the remaining queue unsent. The active send can be paused and
    /// resumed between chunks; failed/canceled files are retained for a quick retry.
    /// </summary>
    public async Task SendFilesAsync(IReadOnlyList<string> localPaths)
    {
        if (!CanSendFile || localPaths.Count == 0)
        {
            return;
        }

        _lastFailedFileSendPaths = null;
        _isSendingFile = true;
        _isFileSendPaused = false;
        _lastFileSendProgress = null;
        _fileSendTotal = localPaths.Count;
        _currentFileSendIndex = 0;
        _noticeTimer.Stop();
        OpenFilesPanel();
        OnPropertyChanged(nameof(IsSendingFile));
        OnPropertyChanged(nameof(CanSendFile));
        OnPropertyChanged(nameof(CanCancelFileSend));
        OnPropertyChanged(nameof(CanPauseFileSend));
        OnPropertyChanged(nameof(IsFileSendPaused));
        OnPropertyChanged(nameof(PauseFileSendButtonText));
        OnPropertyChanged(nameof(CanRetryFileSend));
        OnPropertyChanged(nameof(CanDismissFileSend));
        ClearOutgoingFileProgress();

        using var cts = new CancellationTokenSource();
        _fileSendCts = cts;

        var sent = new List<string>();
        var failures = new List<string>();
        var unsent = new List<string>();
        string? finalNotice = null;
        try
        {
            for (var i = 0; i < localPaths.Count; i++)
            {
                if (cts.IsCancellationRequested || !IsConnected)
                {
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
                NoticeText = localPaths.Count == 1
                    ? $"Sending {displayName}\u2026"
                    : $"Sending {displayName} ({ordinal}/{localPaths.Count})\u2026";
                SetOutgoingFileProgress(0, NoticeText);

                var fileIndex = i;
                var progress = new Progress<FileTransferProgress>(p => Dispatcher.UIThread.Post(() =>
                {
                    lock (_noticeGate)
                    {
                        if (IsConnected && IsSendingFile && _currentFileSendIndex == fileIndex)
                        {
                            _lastFileSendProgress = p;
                            if (!_isFileSendPaused)
                            {
                                var verb = p.Resumed ? "Resuming" : "Sending";
                                var text = FormatFileProgress(verb, p.FileName, p, ordinal, localPaths.Count);
                                NoticeText = text;
                                SetOutgoingFileProgress(p.Percent, text);
                            }
                            else
                            {
                                SetOutgoingFileProgress(p.Percent, NoticeText);
                            }
                        }
                    }
                }));

                var result = await _controller.SendFileAsync(localPath, progress, cts.Token);
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                var savedOrLocalName = result.Success && !string.IsNullOrWhiteSpace(result.SavedFileName)
                    ? result.SavedFileName!
                    : displayName;
                AddFileHistory(
                    direction: "Sent",
                    fileName: savedOrLocalName,
                    status: result.Success
                        ? (result.Resumed ? "Sent (resumed)" : "Sent")
                        : (IsCanceledMessage(result.ErrorMessage) ? "Canceled" : "Failed"),
                    detail: result.Success ? $"To {HostName}" : result.ErrorMessage ?? "Not sent");

                if (result.Success)
                {
                    sent.Add(string.IsNullOrWhiteSpace(result.SavedFileName) ? displayName : result.SavedFileName!);
                }
                else
                {
                    failures.Add($"{displayName}: {result.ErrorMessage}");
                    unsent.Add(localPath);
                    if (!IsConnected)
                    {
                        for (var j = i + 1; j < localPaths.Count; j++)
                        {
                            unsent.Add(localPaths[j]);
                        }

                        break;
                    }
                }
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (cts.IsCancellationRequested)
            {
                finalNotice = sent.Count > 0
                    ? $"File send canceled after {sent.Count} of {localPaths.Count} files."
                    : "File send canceled.";
            }
            else if (failures.Count == 0 && sent.Count == localPaths.Count)
            {
                finalNotice = sent.Count == 1
                    ? $"File sent: {sent[0]}"
                    : $"Sent {sent.Count} files.";
            }
            else if (sent.Count == 0)
            {
                finalNotice = failures.Count > 0
                    ? $"File not sent: {failures[0]}"
                    : "File not sent: the connection was lost.";
            }
            else if (!IsConnected)
            {
                finalNotice = $"Sent {sent.Count} of {localPaths.Count} files before the connection was lost.";
            }
            else
            {
                finalNotice = $"Sent {sent.Count} of {localPaths.Count} files; {failures.Count} failed.";
            }
        }
        catch (Exception ex)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                finalNotice = $"File not sent: {ex.Message}";
            }
        }
        finally
        {
            if (ReferenceEquals(_fileSendCts, cts))
            {
                _fileSendCts = null;
            }

            _lastFailedFileSendPaths = unsent.Count > 0 ? unsent : null;
            _currentFileSendIndex = -1;
            _fileSendTotal = 0;
            _lastFileSendProgress = null;
            _isSendingFile = false;
            _isFileSendPaused = false;
            OnPropertyChanged(nameof(IsSendingFile));
            OnPropertyChanged(nameof(CanSendFile));
            OnPropertyChanged(nameof(CanCancelFileSend));
            OnPropertyChanged(nameof(CanPauseFileSend));
            OnPropertyChanged(nameof(IsFileSendPaused));
            OnPropertyChanged(nameof(PauseFileSendButtonText));
            OnPropertyChanged(nameof(CanRetryFileSend));
            OnPropertyChanged(nameof(CanDismissFileSend));
            ClearOutgoingFileProgress();
        }

        // Apply the final notice after clearing the sending state so any queued progress
        // callbacks posted to the UI loop cannot overwrite it.
        if (finalNotice is not null && Volatile.Read(ref _disposed) == 0)
        {
            lock (_noticeGate)
            {
                ShowTransientNotice(finalNotice);
            }
        }
    }

    /// <summary>Stops the current file transfer and any queued files. Partial host-side data is deleted.</summary>
    public void CancelFileSend() => _fileSendCts?.Cancel();

    /// <summary>Pauses or resumes the active outgoing file send between chunks.</summary>
    public void ToggleFileSendPause()
    {
        if (!_isSendingFile)
        {
            return;
        }

        var paused = !_isFileSendPaused;
        if (!_controller.SetFileSendPaused(paused))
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
                _noticeTimer.Stop();
                var verb = paused ? "Paused" : progress.Resumed ? "Resuming" : "Sending";
                var text = FormatFileProgress(
                    verb,
                    progress.FileName,
                    progress,
                    Math.Max(1, _currentFileSendIndex + 1),
                    Math.Max(1, _fileSendTotal));
                NoticeText = text;
                SetOutgoingFileProgress(progress.Percent, text);
            }
            else if (paused)
            {
                _noticeTimer.Stop();
                NoticeText = "File send paused.";
                SetOutgoingFileProgress(0, NoticeText);
            }
        }
    }

    /// <summary>Dismisses the Retry send action and clears its canceled/failed notice.</summary>
    public void DismissFileSend()
    {
        if (_isSendingFile)
        {
            return;
        }

        _lastFailedFileSendPaths = null;
        _lastFileSendProgress = null;
        _noticeTimer.Stop();
        NoticeText = string.Empty;
        ClearOutgoingFileProgress();
        OnPropertyChanged(nameof(CanRetryFileSend));
        OnPropertyChanged(nameof(CanDismissFileSend));
    }

    /// <summary>Retries the files that failed or were not sent in the previous attempt.</summary>
    public async Task RetryFileSendAsync()
    {
        if (_isSendingFile || _lastFailedFileSendPaths is not { Count: > 0 } || !CanSendFile)
        {
            return;
        }

        var paths = _lastFailedFileSendPaths.ToArray();
        await SendFilesAsync(paths);
    }

    private static string FormatFileProgress(
        string verb,
        string fileName,
        FileTransferProgress progress,
        int ordinal,
        int total)
    {
        var bytes = $"{SessionDiagnostics.FormatBytes(progress.BytesTransferred)} / {SessionDiagnostics.FormatBytes(progress.TotalBytes)}";
        return total <= 1
            ? $"{verb} {fileName} · {progress.Percent:0}% · {bytes}"
            : $"{verb} {fileName} ({ordinal}/{total}) · {progress.Percent:0}% · {bytes}";
    }

    /// <summary>Accepts the host's pending file offer and starts receiving it.</summary>
    public void AcceptIncomingFileOffer(bool autoAcceptForSession = false)
    {
        var offer = _incomingFileOffer;
        if (offer is null)
        {
            return;
        }

        if (IsViewOnly)
        {
            DeclineIncomingFileOffer();
            return;
        }

        if (autoAcceptForSession)
        {
            AutoAcceptIncomingFileForSession = true;
        }

        ClearIncomingFileOffer();
        _noticeTimer.Stop();
        _incomingHostFileDisplayName = offer.FileName;
        _incomingHostFileTotalBytes = offer.FileSize;
        _incomingHostFileWasResumed = offer.IsResume;
        var receivingText = $"Receiving {offer.FileName}…";
        NoticeText = receivingText;
        SetIncomingFileProgress(0, receivingText);
        offer.Accept();
    }

    /// <summary>Declines the host's pending file offer.</summary>
    public void DeclineIncomingFileOffer()
    {
        var offer = _incomingFileOffer;
        if (offer is null)
        {
            return;
        }

        ClearIncomingFileOffer();
        ClearIncomingFileProgress();
        offer.Decline();
        AddFileHistory(
            direction: "Received",
            fileName: offer.FileName,
            status: "Declined",
            detail: "Offer declined");
        ShowTransientNotice("File transfer declined.");
    }

    public void ShowFileError(string message)
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            ShowTransientNotice($"File not sent: {message}");
        }
    }

    /// <summary>Builds the current connection/stream health snapshot for the viewer.</summary>
    public SessionDiagnostics BuildDiagnostics() => new()
    {
        AppVersion = AppInfo.Version,
        HostName = HostName,
        Transport = TransportLabel,
        Authentication = AuthLabel,
        Connected = IsConnected,
        RoundTripMs = _pingMs,
        FrameWidth = FrameWidth,
        FrameHeight = FrameHeight,
        Fps = _fps,
        FramesReceived = Interlocked.Read(ref _framesReceived),
        BytesReceived = Interlocked.Read(ref _bytesReceived),
        Duration = DateTimeOffset.UtcNow - _startedAt,
        GeneratedAtUtc = DateTimeOffset.UtcNow,
    };

    /// <summary>Copies a plain-text diagnostics report to the local clipboard without syncing it to the host.</summary>
    public void CopyDiagnostics()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            var text = BuildDiagnostics().ToText();
            _clipboard.SetText(text);
            // Treat our own copy as already seen so the clipboard poller does not send it to the host.
            _lastClipboardSignature = ClipboardRules.TextSignature(text);
            _clipboardAppliedTick = Environment.TickCount64;
            if (Volatile.Read(ref _disposed) == 0)
            {
                ShowTransientNotice("Diagnostics copied to clipboard.");
            }
        }
        catch
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                ShowTransientNotice("Could not copy diagnostics to the clipboard.");
            }
        }
    }

    /// <summary>
    /// Starts recording incoming video frames to a .drishtirec file. Recording is local-only
    /// (no host notification or protocol change) and works in view-only sessions too.
    /// </summary>
    public bool StartRecording(string? filePath = null)
    {
        if (Volatile.Read(ref _disposed) != 0 || !IsConnected)
        {
            return false;
        }

        SessionRecorder recorder;
        lock (_recordingLock)
        {
            if (_recorder is not null || Volatile.Read(ref _recordingBusy) != 0)
            {
                return false;
            }

            try
            {
                var explicitPath = string.IsNullOrWhiteSpace(filePath)
                    ? null
                    : SessionRecorder.EnsureExtension(Path.GetFullPath(filePath.Trim()));
                recorder = SessionRecorder.Start(
                    HostName,
                    destinationDirectory: _recordingsDirectory,
                    appVersion: AppInfo.Version,
                    filePath: explicitPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException)
            {
                _recordingPath = string.Empty;
                _recordingLimitReached = false;
                AppLog.Warn("Recording", "Could not start recording.");
                ShowTransientNotice("Could not start recording. Check the recordings folder and try again.");
                return false;
            }

            _recorder = recorder;
            _isRecording = true;
            _recordingPath = recorder.FilePath;
            _recordingLimitReached = false;
        }

        AppLog.Info("Recording", "Recording started.");
        RaiseRecordingState();
        ShowTransientNotice($"Recording started: {_recordingPath}");
        return true;
    }

    /// <summary>Stops the active recording and waits until the file is finalized.</summary>
    public Task StopRecordingAsync()
    {
        Task stopTask;
        lock (_recordingLock)
        {
            if (_recorder is null)
            {
                return _recordingStopTask ?? Task.CompletedTask;
            }

            var recorder = _recorder;
            _recorder = null;
            _isRecording = false;
            Volatile.Write(ref _recordingBusy, 1);
            _recordingStopTask = StopRecordingCoreAsync(recorder, _recordingLimitReached);
            stopTask = _recordingStopTask;
        }

        RaiseRecordingState();
        return stopTask;
    }

    private async Task StopRecordingCoreAsync(SessionRecorder recorder, bool limitReached)
    {
        SessionRecordingStopResult result;
        try
        {
            result = await Task.Run(recorder.Stop);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            result = new SessionRecordingStopResult { ErrorMessage = "The recording could not be saved." };
        }

        if (result.Saved)
        {
            LastRecordingPath = result.FilePath;
            _recordingPath = result.FilePath;
            AppLog.Info("Recording", $"Recording saved ({result.FrameCount} frames).");
            if (Volatile.Read(ref _disposed) == 0)
            {
                ShowTransientNotice(limitReached
                    ? $"Recording stopped at the maximum length: {result.FilePath}"
                    : $"Recording saved: {result.FilePath}");
            }
        }
        else if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
        {
            AppLog.Warn("Recording", "Recording failed: " + result.ErrorMessage);
            if (Volatile.Read(ref _disposed) == 0)
            {
                ShowTransientNotice($"Recording failed: {result.ErrorMessage}");
            }
        }
        else
        {
            AppLog.Info("Recording", "Recording stopped with no frames.");
            if (Volatile.Read(ref _disposed) == 0)
            {
                ShowTransientNotice("Recording stopped \u2014 no video frames were captured.");
            }
        }

        Volatile.Write(ref _recordingBusy, 0);
        RaiseRecordingState();
    }

    private async Task ToggleRecordingAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (IsRecording)
        {
            await StopRecordingAsync();
        }
        else
        {
            StartRecording();
        }
    }

    private void RecordFrame(VideoFramePacket frame)
    {
        var recorder = _recorder;
        if (recorder is null)
        {
            return;
        }

        var result = recorder.WriteFrame(frame);
        if (result.Status == SessionRecordingWriteStatus.LimitReached)
        {
            _recordingLimitReached = true;
            Dispatcher.UIThread.Post(() => _ = StopRecordingAsync());
        }
        else if (result.Status == SessionRecordingWriteStatus.Failed)
        {
            Dispatcher.UIThread.Post(() => _ = StopRecordingAsync());
        }
    }

    private void RaiseRecordingState()
    {
        OnPropertyChanged(nameof(IsRecording));
        OnPropertyChanged(nameof(CanRecord));
        OnPropertyChanged(nameof(RecordingButtonText));
        OnPropertyChanged(nameof(RecordingIndicatorText));
        OnPropertyChanged(nameof(RecordingPath));
        OnPropertyChanged(nameof(LastRecordingPath));
        ToggleRecordingCommand?.RaiseCanExecuteChanged();
    }

    private static string FormatRecordingTime(TimeSpan elapsed)
    {
        var totalSeconds = (int)Math.Max(0, elapsed.TotalSeconds);
        return $"{totalSeconds / 60:00}:{totalSeconds % 60:00}";
    }

    private void ToggleAudioMute()
    {
        if (!IsAudioSupported || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _isAudioMuted = !_isAudioMuted;
        OnPropertyChanged(nameof(IsAudioMuted));
        OnPropertyChanged(nameof(AudioButtonText));
        OnPropertyChanged(nameof(AudioButtonToolTip));
        lock (_audioGate)
        {
            try
            {
                _audioPlayback.Volume = _isAudioMuted ? AudioRules.MinVolume : AudioRules.DefaultVolume;
            }
            catch
            {
                // Playback failures are best effort.
            }
        }
    }

    private void OnTransportChanged(TransportKind kind)
    {
        if (kind != TransportKind.Relay)
        {
            return;
        }

        _info = _info with { TransportKind = TransportKind.Relay };
        Dispatcher.UIThread.Post(() => TransportLabel = "Relay connection");
    }

    private void OnAudio(byte[] pcm)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            !IsAudioSupported ||
            !AudioRules.IsValidChunk(pcm))
        {
            return;
        }

        lock (_audioGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || _isAudioMuted)
            {
                return;
            }

            if (!_audioStarted && !_audioStartFailed)
            {
                try
                {
                    _audioPlayback.Volume = AudioRules.DefaultVolume;
                }
                catch
                {
                    // ignored
                }

                bool started;
                try
                {
                    started = _audioPlayback.Start();
                }
                catch
                {
                    started = false;
                }

                if (started)
                {
                    _audioStarted = true;
                }
                else
                {
                    _audioStartFailed = true;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (Volatile.Read(ref _disposed) == 0)
                        {
                            ShowTransientNotice("Audio playback is unavailable on this PC.");
                        }
                    });
                    return;
                }
            }

            if (_audioStarted)
            {
                try
                {
                    _audioPlayback.AddPcm(pcm, 0, pcm.Length);
                }
                catch
                {
                    // Playback failures are best effort.
                }
            }
        }
    }

    private void StopAudioPlayback()
    {
        lock (_audioGate)
        {
            if (!_audioStarted)
            {
                return;
            }

            _audioStarted = false;
            try
            {
                _audioPlayback.Stop();
            }
            catch
            {
                // ignored
            }
        }
    }

    private void AddFileHistory(string direction, string fileName, string status, string detail)
    {
        var safeName = string.IsNullOrWhiteSpace(fileName) ? "file" : fileName;
        FileHistory.Insert(0, new FileTransferHistoryItem
        {
            Direction = direction,
            FileName = safeName,
            Status = status,
            Detail = string.IsNullOrWhiteSpace(detail) ? string.Empty : detail,
        });
        while (FileHistory.Count > 100)
        {
            FileHistory.RemoveAt(FileHistory.Count - 1);
        }

        OnPropertyChanged(nameof(HasFileHistory));
        OnPropertyChanged(nameof(NoFileHistory));
        OnPropertyChanged(nameof(FilesButtonText));
    }

    private static bool IsCanceledMessage(string? message) =>
        !string.IsNullOrWhiteSpace(message) &&
        message.Contains("cancel", StringComparison.OrdinalIgnoreCase);

    private void SetOutgoingFileProgress(double percent, string text)
    {
        _hasOutgoingFileProgress = true;
        _outgoingFileProgressPercent = Math.Clamp(percent, 0, 100);
        _outgoingFileProgressText = text ?? string.Empty;
        OnPropertyChanged(nameof(HasOutgoingFileProgress));
        OnPropertyChanged(nameof(OutgoingFileProgressPercent));
        OnPropertyChanged(nameof(OutgoingFileProgressPercentText));
        OnPropertyChanged(nameof(OutgoingFileProgressText));
        OnPropertyChanged(nameof(HasAnyFileProgress));
    }

    private void ClearOutgoingFileProgress()
    {
        if (!_hasOutgoingFileProgress &&
            _outgoingFileProgressPercent == 0 &&
            _outgoingFileProgressText.Length == 0)
        {
            return;
        }

        _hasOutgoingFileProgress = false;
        _outgoingFileProgressPercent = 0;
        _outgoingFileProgressText = string.Empty;
        OnPropertyChanged(nameof(HasOutgoingFileProgress));
        OnPropertyChanged(nameof(OutgoingFileProgressPercent));
        OnPropertyChanged(nameof(OutgoingFileProgressPercentText));
        OnPropertyChanged(nameof(OutgoingFileProgressText));
        OnPropertyChanged(nameof(HasAnyFileProgress));
    }

    private void SetIncomingFileProgress(double percent, string text)
    {
        _hasIncomingFileProgress = true;
        _incomingFileProgressPercent = Math.Clamp(percent, 0, 100);
        _incomingFileProgressText = text ?? string.Empty;
        OnPropertyChanged(nameof(HasIncomingFileProgress));
        OnPropertyChanged(nameof(IncomingFileProgressPercent));
        OnPropertyChanged(nameof(IncomingFileProgressPercentText));
        OnPropertyChanged(nameof(IncomingFileProgressText));
        OnPropertyChanged(nameof(HasAnyFileProgress));
    }

    private void ClearIncomingFileProgress()
    {
        _incomingHostFileDisplayName = string.Empty;
        _incomingHostFileTotalBytes = 0;
        _incomingHostFileWasResumed = false;
        if (!_hasIncomingFileProgress &&
            _incomingFileProgressPercent == 0 &&
            _incomingFileProgressText.Length == 0)
        {
            return;
        }

        _hasIncomingFileProgress = false;
        _incomingFileProgressPercent = 0;
        _incomingFileProgressText = string.Empty;
        OnPropertyChanged(nameof(HasIncomingFileProgress));
        OnPropertyChanged(nameof(IncomingFileProgressPercent));
        OnPropertyChanged(nameof(IncomingFileProgressPercentText));
        OnPropertyChanged(nameof(IncomingFileProgressText));
        OnPropertyChanged(nameof(HasAnyFileProgress));
    }

    private void ClearAllFileProgress()
    {
        ClearOutgoingFileProgress();
        ClearIncomingFileProgress();
    }

    private void ShowTransientNotice(string text)
    {
        NoticeText = text;
        _noticeTimer.Stop();
        _noticeTimer.Start();
    }

    private void SendPing()
    {
        if (!IsConnected || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var id = Interlocked.Increment(ref _pingCounter);
        _pendingPingId = id;
        _pingSentAtTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        _ = _controller.PingAsync(id);
    }

    private void OnStatsTick()
    {
        if (_isRecording)
        {
            OnPropertyChanged(nameof(RecordingIndicatorText));
        }

        if (!IsConnected)
        {
            return;
        }

        _fps = Interlocked.Exchange(ref _framesThisSecond, 0);
        if (FrameWidth > 0 && FrameHeight > 0)
        {
            if (_pingMs > 0)
            {
                var quality = ConnectionQualityRules.Label(ConnectionQualityRules.Classify(_pingMs));
                StatsText = $"{quality} · {FrameWidth}×{FrameHeight} · {_fps} fps · {_pingMs} ms";
            }
            else
            {
                StatsText = $"{FrameWidth}×{FrameHeight} · {_fps} fps";
            }
        }
    }

    private void PollLocalClipboard()
    {
        if (!IsConnected || IsViewOnly || Volatile.Read(ref _disposed) != 0 || !_info.SupportsClipboard)
        {
            return;
        }

        // Give the host's clipboard update a moment to land in the local clipboard before comparing.
        if (Environment.TickCount64 - _clipboardAppliedTick < 1200)
        {
            return;
        }

        var currentToken = _clipboard.ChangeToken;
        if (currentToken is long token && _lastClipboardChangeToken == token)
        {
            return;
        }

        var content = ClipboardRules.Read(_clipboard);
        if (content is null)
        {
            _lastClipboardChangeToken = currentToken;
            return;
        }

        if (content.Text is not null && content.Text.Length > MaxClipboardCharsToSend)
        {
            _lastClipboardChangeToken = currentToken;
            return;
        }

        if (content.Signature == _lastClipboardSignature || content.Signature == _appliedFromHostSignature)
        {
            _lastClipboardChangeToken = currentToken;
            return;
        }

        if (content.Files.Length > 0)
        {
            if (_clipboardFilesSyncing)
            {
                return;
            }

            _lastClipboardChangeToken = currentToken;
            _lastClipboardSignature = content.Signature;
            _ = SyncClipboardFilesAsync(content.Files);
            return;
        }

        _lastClipboardChangeToken = currentToken;
        _lastClipboardSignature = content.Signature;
        if (content.ImagePng is not null)
        {
            _ = _controller.SendClipboardImageAsync(content.ImagePng);
        }
        else if (content.Text is not null)
        {
            _ = _controller.SetClipboardAsync(content.Text);
        }
    }

    private async Task SyncClipboardFilesAsync(string[] files)
    {
        _clipboardFilesSyncing = true;
        try
        {
            var group = Guid.NewGuid().ToString("D");
            for (var i = 0; i < files.Length; i++)
            {
                if (!IsConnected || IsViewOnly || Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                var result = await _controller.SendFileAsync(
                    files[i],
                    null,
                    CancellationToken.None,
                    group,
                    clipboardLast: i == files.Length - 1);
                if (!result.Success)
                {
                    if (IsConnected && !IsViewOnly && Volatile.Read(ref _disposed) == 0)
                    {
                        ShowTransientNotice($"Clipboard files not synced: {result.ErrorMessage}");
                    }

                    return;
                }
            }
        }
        catch
        {
            // Clipboard sync is best effort; session/transport failures are handled by the controller.
        }
        finally
        {
            _clipboardFilesSyncing = false;
        }
    }

    private void OnFrame(VideoFramePacket frame)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        RecordFrame(frame);
        Interlocked.Increment(ref _framesReceived);
        Interlocked.Add(ref _bytesReceived, frame.Data.Length);

        bool startDecode;
        lock (_frameLock)
        {
            _pendingFrame = frame;
            startDecode = !_decodeRunning;
            if (startDecode)
            {
                _decodeRunning = true;
            }
        }

        if (startDecode)
        {
            _ = Task.Run(DecodeLoopAsync);
        }
    }

    private void DecodeLoopAsync()
    {
        while (true)
        {
            VideoFramePacket? frame;
            lock (_frameLock)
            {
                frame = _pendingFrame;
                _pendingFrame = null;
                if (frame is null)
                {
                    _decodeRunning = false;
                    return;
                }
            }

            Bitmap? bitmap = null;
            try
            {
                using var stream = new MemoryStream(frame.Data);
                bitmap = new Bitmap(stream);
            }
            catch
            {
                // A corrupt or truncated frame is skipped; the next frame replaces it.
            }

            if (bitmap is null)
            {
                continue;
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                bitmap.Dispose();
                lock (_frameLock)
                {
                    _pendingFrame = null;
                    _decodeRunning = false;
                }

                return;
            }

            var width = frame.Width > 0 ? frame.Width : bitmap.PixelSize.Width;
            var height = frame.Height > 0 ? frame.Height : bitmap.PixelSize.Height;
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
                FrameWidth = width;
                FrameHeight = height;
                Interlocked.Increment(ref _framesThisSecond);
            });
        }
    }

    private void OnDisplaysChanged(IReadOnlyList<DisplayInfo> displays)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            var selectedIndex = _selectedDisplay?.Index ?? 0;
            var nextChoices = new List<DisplayChoice>(displays.Count);
            for (var i = 0; i < displays.Count; i++)
            {
                var display = displays[i];
                var name = display.Primary ? "Primary display" : $"Display {i + 1}";
                nextChoices.Add(new DisplayChoice
                {
                    Index = display.Index,
                    Label = $"{name} \u00B7 {display.Width}\u00D7{display.Height}",
                });
            }

            if (nextChoices.Count == 0)
            {
                nextChoices.Add(new DisplayChoice { Index = 0, Label = "Primary display" });
            }

            _initializing = true;
            Displays.Clear();
            foreach (var choice in nextChoices)
            {
                Displays.Add(choice);
            }

            _selectedDisplay = nextChoices.FirstOrDefault(c => c.Index == selectedIndex) ?? nextChoices[0];
            OnPropertyChanged(nameof(SelectedDisplay));
            OnPropertyChanged(nameof(HasMultipleDisplays));
            _initializing = false;
        });
    }

    private void OnControl(ControlMessage message)
    {
        switch (message.Type)
        {
            case ControlTypes.Pong:
                if (message.Id == _pendingPingId)
                {
                    var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(_pingSentAtTicks);
                    _pingMs = (int)Math.Clamp(elapsed.TotalMilliseconds, 0, 9999);
                    _pendingPingId = -1;
                }

                break;

            case ControlTypes.Notice:
                var text = message.Message ?? message.Reason;
                if (!string.IsNullOrWhiteSpace(text))
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (Volatile.Read(ref _disposed) == 0)
                        {
                            ShowTransientNotice(text);
                        }
                    });
                }

                break;
        }
    }

    private void OnClipboard(string text)
    {
        if (IsViewOnly)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (Volatile.Read(ref _disposed) != 0 || IsViewOnly)
            {
                return;
            }

            var signature = ClipboardRules.TextSignature(text);
            _appliedFromHostSignature = signature;
            _clipboardAppliedTick = Environment.TickCount64;
            _lastClipboardSignature = signature;
            try
            {
                _clipboard.SetText(text);
            }
            catch
            {
                // Local clipboard may be locked; ignore.
            }
        });
    }

    private void OnClipboardImage(byte[] png)
    {
        if (IsViewOnly || !ClipboardRules.IsValidImage(png))
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (Volatile.Read(ref _disposed) != 0 || IsViewOnly)
            {
                return;
            }

            var signature = ClipboardRules.ImageSignature(png);
            _appliedFromHostSignature = signature;
            _clipboardAppliedTick = Environment.TickCount64;
            _lastClipboardSignature = signature;
            try
            {
                _clipboard.SetImagePng(png);
            }
            catch
            {
                // Local clipboard may be locked; ignore.
            }
        });
    }

    private void OnClipboardFiles(IReadOnlyList<string> paths)
    {
        if (IsViewOnly || paths.Count == 0)
        {
            return;
        }

        var files = paths.ToArray();
        Dispatcher.UIThread.Post(() =>
        {
            if (Volatile.Read(ref _disposed) != 0 || IsViewOnly)
            {
                return;
            }

            var signature = ClipboardRules.FilesSignature(files);
            _appliedFromHostSignature = signature;
            _clipboardAppliedTick = Environment.TickCount64;
            _lastClipboardSignature = signature;
            try
            {
                _clipboard.SetFiles(files);
            }
            catch
            {
                // Local clipboard may be locked; ignore.
            }

            ShowTransientNotice(files.Length == 1
                ? $"Clipboard file received: {Path.GetFileName(files[0])}"
                : $"Clipboard files received: {files.Length}");
        });
    }

    private void OnHostFileOffered(HostFileOffer offer)
    {
        if (Volatile.Read(ref _disposed) != 0 || IsViewOnly)
        {
            offer.Decline();
            return;
        }

        if (_autoAcceptHostFileOffers)
        {
            offer.Accept();
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (Volatile.Read(ref _disposed) != 0 || IsViewOnly || !IsConnected)
            {
                offer.Decline();
                return;
            }

            if (_autoAcceptHostFileOffers)
            {
                offer.Accept();
                return;
            }

            if (_incomingFileOffer is not null)
            {
                offer.Decline();
                return;
            }

            ClearIncomingFileProgress();
            _incomingFileOffer = offer;
            _incomingHostFileDisplayName = offer.FileName;
            var resumeText = offer.IsResume && offer.FileSize > 0
                ? $" · resume at {(double)offer.ResumeOffset / offer.FileSize * 100:0}%"
                : string.Empty;
            _incomingFileOfferText = $"{offer.FileName} · {SessionDiagnostics.FormatBytes(offer.FileSize)}{resumeText}";
            OpenFilesPanel();
            OnPropertyChanged(nameof(IncomingFileOfferText));
            OnPropertyChanged(nameof(HasIncomingFileOffer));

            // Hide the prompt automatically if the offer expires or the session ends first.
            _ = offer.Decision.ContinueWith(
                _ => Dispatcher.UIThread.Post(() =>
                {
                    if (ReferenceEquals(_incomingFileOffer, offer))
                    {
                        ClearIncomingFileOffer();
                    }
                }),
                TaskScheduler.Default);
        });
    }

    private void OnHostFileProgress(FileTransferProgress progress)
    {
        var version = Volatile.Read(ref _incomingHostFileEventVersion);
        Dispatcher.UIThread.Post(() =>
        {
            if (Volatile.Read(ref _disposed) != 0 ||
                !IsConnected ||
                _incomingFileOffer is not null ||
                version != Volatile.Read(ref _incomingHostFileEventVersion))
            {
                return;
            }

            _noticeTimer.Stop();
            _incomingHostFileDisplayName = progress.FileName;
            _incomingHostFileTotalBytes = progress.TotalBytes;
            _incomingHostFileWasResumed = progress.Resumed;
            var verb = progress.Resumed ? "Resuming" : "Receiving";
            var text = $"{verb} {progress.FileName} · {progress.Percent:0}% · " +
                $"{SessionDiagnostics.FormatBytes(progress.BytesTransferred)} / {SessionDiagnostics.FormatBytes(progress.TotalBytes)}";
            NoticeText = text;
            SetIncomingFileProgress(progress.Percent, text);
        });
    }

    private void OnHostFileCompleted(FileTransferResult result)
    {
        Interlocked.Increment(ref _incomingHostFileEventVersion);
        Dispatcher.UIThread.Post(() =>
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            var displayName = result.Success && !string.IsNullOrWhiteSpace(result.SavedFileName)
                ? result.SavedFileName!
                : _incomingHostFileDisplayName;
            var wasResumed = result.Resumed || _incomingHostFileWasResumed;
            ClearIncomingFileOffer();
            ClearIncomingFileProgress();
            if (result.Success)
            {
                var resumedText = wasResumed ? " (resumed)" : string.Empty;
                AddFileHistory(
                    direction: "Received",
                    fileName: displayName,
                    status: wasResumed ? "Received (resumed)" : "Received",
                    detail: $"From {HostName}");
                ShowTransientNotice(string.IsNullOrWhiteSpace(result.SavedFileName)
                    ? $"File received{resumedText}."
                    : $"File received{resumedText}: {result.SavedFileName}");
            }
            else if (IsCanceledMessage(result.ErrorMessage))
            {
                if (!string.IsNullOrWhiteSpace(displayName))
                {
                    AddFileHistory(
                        direction: "Received",
                        fileName: displayName,
                        status: "Canceled",
                        detail: "Transfer canceled");
                }

                ShowTransientNotice("File transfer canceled.");
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(displayName))
                {
                    AddFileHistory(
                        direction: "Received",
                        fileName: displayName,
                        status: "Failed",
                        detail: result.ErrorMessage ?? "Not received");
                }

                ShowTransientNotice($"File not received: {result.ErrorMessage}");
            }
        });
    }

    private void ClearIncomingFileOffer()
    {
        if (_incomingFileOffer is null)
        {
            return;
        }

        _incomingFileOffer = null;
        _incomingFileOfferText = string.Empty;
        OnPropertyChanged(nameof(HasIncomingFileOffer));
        OnPropertyChanged(nameof(IncomingFileOfferText));
    }

    private void OnClosed(string reason)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            OnPropertyChanged(nameof(IsReconnecting));
            OnPropertyChanged(nameof(CanReconnect));
            OnPropertyChanged(nameof(ReconnectButtonText));
            if (_needsReconnectSecret)
            {
                _needsReconnectSecret = false;
                OnPropertyChanged(nameof(HasReconnectSecretPrompt));
                OnPropertyChanged(nameof(UsesReconnectCode));
                OnPropertyChanged(nameof(IsReconnectSecretPassword));
                OnPropertyChanged(nameof(ReconnectSecretPromptText));
            }

            ReconnectSecretInput = string.Empty;
            if (_autoAcceptHostFileOffers)
            {
                _autoAcceptHostFileOffers = false;
                OnPropertyChanged(nameof(AutoAcceptIncomingFileForSession));
            }

            IsConnected = false;
            _isFileSendPaused = false;
            OnPropertyChanged(nameof(IsFileSendPaused));
            OnPropertyChanged(nameof(PauseFileSendButtonText));
            OnPropertyChanged(nameof(CanPauseFileSend));
            var hadFileProgress = HasAnyFileProgress;
            _ = StopRecordingAsync();
            StopAudioPlayback();
            StopTimers();
            ClearIncomingFileOffer();
            ClearAllFileProgress();
            if (hadFileProgress)
            {
                NoticeText = string.Empty;
            }

            _lastFailedFileSendPaths = null;
            OnPropertyChanged(nameof(CanRetryFileSend));
            OnPropertyChanged(nameof(CanDismissFileSend));
            (OverlayTitle, OverlayMessage) = reason switch
            {
                "disconnected" => ("Session ended", "You disconnected from the remote PC."),
                "host_closed" => ("Session ended", "The remote PC ended the session."),
                "security_error" => ("Connection closed", "The session failed its security check and was closed."),
                "disposed" => ("Session ended", "The viewer was closed."),
                _ => ("Connection lost", "The connection to the remote PC was interrupted."),
            };

            ShowOverlay = true;
            RecordHistory(reason);
        });
    }

    private void StopTimers()
    {
        _statsTimer.Stop();
        _pingTimer.Stop();
        _clipboardTimer.Stop();
        _noticeTimer.Stop();
    }

    private void RecordHistory(string reason)
    {
        if (Interlocked.Exchange(ref _historyRecorded, 1) != 0)
        {
            return;
        }

        var outcome = reason switch
        {
            "disconnected" or "host_closed" or "disposed" => "completed",
            "security_error" => "security_error",
            _ => "connection_lost",
        };

        var duration = (int)Math.Max(0, (DateTimeOffset.UtcNow - _startedAt).TotalSeconds);
        var entry = new SessionHistoryEntry
        {
            Direction = "outgoing",
            PeerName = _info.HostName,
            Mode = _info.TransportKind == TransportKind.DirectUdp
                ? "p2p"
                : _info.Mode == ConnectionMode.Direct ? "direct" : "relay",
            AuthMode = _info.AuthMode,
            Outcome = outcome,
            DurationSeconds = duration,
        };

        try
        {
            _recordHistory(entry);
        }
        catch
        {
            // History persistence must never break viewer shutdown.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _controller.VideoFrameReceived -= OnFrame;
        _controller.ControlReceived -= OnControl;
        _controller.DisplaysChanged -= OnDisplaysChanged;
        _controller.ClipboardReceived -= OnClipboard;
        _controller.ClipboardImageReceived -= OnClipboardImage;
        _controller.ClipboardFilesReceived -= OnClipboardFiles;
        _controller.HostFileOffered -= OnHostFileOffered;
        _controller.HostFileProgress -= OnHostFileProgress;
        _controller.HostFileCompleted -= OnHostFileCompleted;
        _controller.ChatMessageReceived -= OnChatMessage;
        _controller.AudioReceived -= OnAudio;
        _controller.TransportChanged -= OnTransportChanged;
        _controller.Closed -= OnClosed;

        var pendingOffer = _incomingFileOffer;
        _incomingFileOffer = null;
        pendingOffer?.Decline();

        _fileSendCts?.Cancel();
        ClearAllFileProgress();
        await StopRecordingAsync();
        StopAudioPlayback();
        try
        {
            _audioPlayback.Dispose();
        }
        catch
        {
            // ignored
        }

        StopTimers();
        RecordHistory("disposed");

        try
        {
            await _controller.DisposeAsync();
        }
        catch
        {
            // ignored
        }

        void ReleaseBitmap()
        {
            lock (_frameLock)
            {
                _pendingFrame = null;
            }

            var old = VideoSource;
            VideoSource = null;
            old?.Dispose();
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            ReleaseBitmap();
        }
        else
        {
            Dispatcher.UIThread.Post(ReleaseBitmap);
        }
    }
}
