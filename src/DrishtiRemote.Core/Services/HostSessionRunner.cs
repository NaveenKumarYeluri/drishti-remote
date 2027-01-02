using System.Diagnostics;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;
using DrishtiRemote.Core.Platform;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Session;

namespace DrishtiRemote.Core.Services;

/// <summary>
/// Runs one accepted host session: serves session info, streams the selected display as
/// adaptive JPEG video, injects remote input, and synchronizes clipboard text. One runner
/// owns its <see cref="SecureSession"/> and disposes it when the session ends.
/// </summary>
internal sealed class HostSessionRunner
{
    private const int MaxClipboardChars = 1024 * 1024;
    private const int MaxTextInputChars = 4096;
    private const int MaxPendingClipboardGroups = 2;
    private const int MaxClipboardGroupsPerWindow = 10;
    private const long ClipboardGroupTtlMs = 60_000;
    private const long ClipboardGroupRateWindowMs = 60_000;
    private static readonly TimeSpan IncomingFileOfferTimeout = TimeSpan.FromSeconds(60);

    internal const string SecureDesktopActiveNotice =
        "The Windows secure desktop is active (for example, a UAC prompt). Screen capture and remote input are unavailable there.";

    internal const string SecureDesktopEndedNotice = "The Windows secure desktop closed. Screen sharing resumed.";

    private readonly SecureSession _session;
    private readonly IScreenCapture _capture;
    private readonly IInputSink _input;
    private readonly IClipboardAccess _clipboard;
    private readonly IAudioCapture? _audioCapture;
    private readonly string _hostName;
    private readonly string _controllerName;
    private readonly string _platform;
    private readonly string _version;
    private readonly bool _viewOnly;
    private readonly Func<HostFileOfferPrompt, CancellationToken, Task<bool>>? _requestFileOffer;
    private volatile bool _autoAcceptIncomingFiles;
    private bool _audioSupported;
    private readonly bool _controllerSupportsAdpcmAudio;
    private readonly string _receiveDirectory;
    private readonly ConcurrentDictionary<Guid, IncomingFile> _incomingFiles = new();
    private readonly object _incomingOfferGate = new();
    private PendingIncomingOffer? _pendingIncomingOffer;
    private readonly Dictionary<string, ClipboardFileBatch> _clipboardFileGroups = new();
    private readonly Queue<long> _clipboardGroupTimestamps = new();
    private readonly object _clipboardFileGroupsLock = new();
    private readonly SemaphoreSlim _clipboardFileSendGate = new(1, 1);
    private readonly SemaphoreSlim _outgoingFileGate = new(1, 1);
    private readonly object _outgoingFileLock = new();
    private readonly object _streamGate = new();
    private readonly object _clipboardGate = new();
    private PendingOutgoingFile? _outgoingFile;

    // Video starts only after session_info is sent, so the controller never sees frames before
    // it knows the display layout (and never drops an unchanged first frame).
    private readonly TaskCompletionSource _infoSent = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private IReadOnlyList<DisplayInfo> _displays;
    private int _selectedDisplay;
    private int _quality;
    private int _maxFps;
    private double _scale;
    private bool _paused;
    private long _streamRevision;
    private string? _clipboardSignature;
    private long _clipboardAppliedAtMs = long.MinValue / 2;
    private string _outcome = "completed";

    /// <summary>Raised on the receive loop when the controller sends a valid chat message.</summary>
    public event Action<string>? ChatMessageReceived;

    public HostSessionRunner(
        SecureSession session,
        HostOptions options,
        IScreenCapture capture,
        IInputSink input,
        IClipboardAccess clipboard,
        bool viewOnly = false,
        IAudioCapture? audioCapture = null,
        string controllerName = "",
        Func<HostFileOfferPrompt, CancellationToken, Task<bool>>? requestFileOffer = null,
        bool controllerSupportsAdpcmAudio = false)
    {
        _session = session;
        _capture = capture;
        _input = input;
        _clipboard = clipboard;
        _audioCapture = audioCapture;
        _viewOnly = viewOnly;
        _controllerSupportsAdpcmAudio = controllerSupportsAdpcmAudio;
        _controllerName = string.IsNullOrWhiteSpace(controllerName) ? "Controller" : controllerName.Trim();
        _requestFileOffer = requestFileOffer;
        _autoAcceptIncomingFiles = options.AutoAcceptFiles;
        _hostName = string.IsNullOrWhiteSpace(options.DisplayName) ? Environment.MachineName : options.DisplayName.Trim();
        _platform = options.Platform;
        _version = options.Version;
        _receiveDirectory = string.IsNullOrWhiteSpace(options.ReceivedFilesDirectory)
            ? FileTransferRules.GetDefaultReceiveDirectory()
            : options.ReceivedFilesDirectory!;
        _quality = Math.Clamp(options.DefaultJpegQuality, 20, 95);
        _maxFps = Math.Clamp(options.DefaultMaxFps, 1, 30);
        _scale = double.IsFinite(options.DefaultScale) ? Math.Clamp(options.DefaultScale, 0.25, 1.0) : 1.0;

        try
        {
            _displays = capture.GetDisplays();
        }
        catch
        {
            _displays = [new DisplayInfo { Index = 0, Name = "DISPLAY1", Width = 1920, Height = 1080, Primary = true }];
        }

        if (_displays.Count == 0)
        {
            _displays = [new DisplayInfo { Index = 0, Name = "DISPLAY1", Width = 1920, Height = 1080, Primary = true }];
        }
    }

    /// <summary>Runs until the controller disconnects, the transport fails, or <paramref name="serviceToken"/> is cancelled.</summary>
    public async Task<string> RunAsync(CancellationToken serviceToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(serviceToken);
        var ct = linked.Token;

        Task? audioTask = null;
        if (_audioCapture is not null)
        {
            var audioChannel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(32)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest,
                AllowSynchronousContinuations = false,
            });
            try
            {
                _audioSupported = _audioCapture.TryStart(chunk => audioChannel.Writer.TryWrite(chunk));
            }
            catch
            {
                _audioSupported = false;
            }

            if (_audioSupported)
            {
                audioTask = Task.Run(() => AudioLoopAsync(audioChannel.Reader, ct), CancellationToken.None);
            }
        }

        var receiveTask = Task.Run(() => ReceiveLoopAsync(ct), CancellationToken.None);
        var videoTask = Task.Run(() => VideoLoopAsync(ct), CancellationToken.None);
        var clipboardTask = Task.Run(() => ClipboardLoopAsync(ct), CancellationToken.None);

        try
        {
            // The receive loop ends when the peer leaves, disconnects, or the transport breaks.
            await receiveTask.ConfigureAwait(false);
        }
        catch
        {
            // Faults are classified inside ReceiveLoopAsync.
        }

        linked.Cancel();
        try
        {
            _audioCapture?.Stop();
        }
        catch
        {
            // Best-effort capture stop.
        }

        FailPendingOutgoingFile("The session ended.");
        try
        {
            await Task.WhenAll(videoTask, clipboardTask, audioTask ?? Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch
        {
            // Loops may end with cancellation or transport errors; both are expected here.
        }

        try
        {
            _audioCapture?.Dispose();
        }
        catch
        {
            // Best-effort capture disposal.
        }

        CleanupIncomingFiles();
        lock (_clipboardFileGroupsLock)
        {
            _clipboardFileGroups.Clear();
            _clipboardGroupTimestamps.Clear();
        }

        try
        {
            await _session.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // ignored
        }

        return _outcome;
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var packet = await _session.ReceiveAsync(ct).ConfigureAwait(false);
                if (packet is null)
                {
                    break;
                }

                switch (packet)
                {
                    case SessionPacket.Control control:
                        if (!await HandleControlAsync(control.Message, ct).ConfigureAwait(false))
                        {
                            return;
                        }

                        break;

                    case SessionPacket.ClipboardText clipboard:
                        if (!_viewOnly)
                        {
                            ApplyClipboardFromController(clipboard.Text);
                        }

                        break;

                    case SessionPacket.ClipboardImage clipboardImage:
                        if (!_viewOnly)
                        {
                            ApplyClipboardImageFromController(clipboardImage.Png);
                        }

                        break;

                    case SessionPacket.FileChunk chunk:
                        if (!_viewOnly)
                        {
                            await HandleFileChunkAsync(chunk.Chunk, ct).ConfigureAwait(false);
                        }

                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Session is ending.
        }
        catch (CryptographicException)
        {
            _outcome = "error";
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
            _outcome = "closed";
        }
        catch
        {
            // Relay transport errors and other transport-specific exceptions also mean the peer is gone.
            _outcome = "closed";
        }
    }

    private async Task<bool> HandleControlAsync(ControlMessage message, CancellationToken ct)
    {
        switch (message.Type)
        {
            case ControlTypes.Hello:
                await SendSessionInfoAsync(ct).ConfigureAwait(false);
                return true;

            case ControlTypes.SelectDisplay:
                SelectDisplay(message.Display ?? 0);
                return true;

            case ControlTypes.SetStream:
                ApplyStreamSettings(message);
                return true;

            case ControlTypes.MouseMove:
                if (!_viewOnly && message.Nx is double nx && message.Ny is double ny && GetSelectedDisplay() is { } moveDisplay)
                {
                    SafeInput(() => _input.MouseMove(nx, ny, moveDisplay));
                }

                return true;

            case ControlTypes.MouseButton:
                if (!_viewOnly && GetSelectedDisplay() is { } buttonDisplay)
                {
                    var button = message.Button ?? MouseButtons.Left;
                    var down = message.Down ?? false;
                    var bx = message.Nx ?? double.NaN;
                    var by = message.Ny ?? double.NaN;
                    SafeInput(() => _input.MouseButton(button, down, bx, by, buttonDisplay));
                }

                return true;

            case ControlTypes.MouseWheel:
                if (!_viewOnly)
                {
                    var delta = Math.Clamp(message.Delta ?? 0, -1200, 1200);
                    SafeInput(() => _input.MouseWheel(delta));
                }

                return true;

            case ControlTypes.Key:
                if (!_viewOnly)
                {
                    var vk = message.Vk ?? 0;
                    var keyDown = message.Down ?? false;
                    var extended = message.Extended ?? false;
                    SafeInput(() => _input.Key(vk, keyDown, extended));
                }

                return true;

            case ControlTypes.Text:
                if (!_viewOnly && !string.IsNullOrEmpty(message.Text) && message.Text.Length <= MaxTextInputChars)
                {
                    SafeInput(() => _input.Text(message.Text));
                }

                return true;

            case ControlTypes.ClipboardGet:
                if (_viewOnly)
                {
                    return true;
                }

                await AnswerClipboardGetAsync(ct).ConfigureAwait(false);
                return true;

            case ControlTypes.ClipboardSet:
                if (!_viewOnly)
                {
                    ApplyClipboardFromController(message.Text ?? string.Empty);
                }

                return true;

            case ControlTypes.Ping:
                var hostTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await _session.SendControlAsync(new ControlMessage
                {
                    Type = ControlTypes.Pong,
                    Id = message.Id,
                    TimestampMs = message.TimestampMs,
                    HostTimeMs = hostTime,
                }, ct).ConfigureAwait(false);
                return true;

            case ControlTypes.Disconnect:
                return false;

            case ControlTypes.FileStart:
                await HandleFileStartAsync(message, ct).ConfigureAwait(false);
                return true;

            case ControlTypes.FileComplete:
                await HandleFileCompleteAsync(message, ct).ConfigureAwait(false);
                return true;

            case ControlTypes.FileCancel:
                HandleFileCancel(message);
                return true;

            case ControlTypes.HostFileAccept:
            case ControlTypes.HostFileReject:
            case ControlTypes.HostFileDone:
            case ControlTypes.HostFileError:
                CompletePendingOutgoingFile(message);
                return true;

            case ControlTypes.Chat:
                // Chat is communication, not remote control, so it stays available in view-only sessions.
                if (ChatRules.TryNormalize(message.ChatText, out var chatText, out _))
                {
                    try
                    {
                        ChatMessageReceived?.Invoke(chatText);
                    }
                    catch
                    {
                        // Listener failures must not break the session receive loop.
                    }
                }

                return true;

            default:
                return true;
        }
    }

    /// <summary>Sends an encrypted chat message to the connected controller.</summary>
    public async Task<ChatSendResult> SendChatAsync(string text, CancellationToken cancellationToken = default)
    {
        if (!ChatRules.TryNormalize(text, out var normalized, out var error))
        {
            return ChatSendResult.Fail(error ?? "Enter a message to send.");
        }

        if (_session.IsClosed)
        {
            return ChatSendResult.Fail("The session is not connected.");
        }

        try
        {
            await _session.SendControlAsync(new ControlMessage
            {
                Type = ControlTypes.Chat,
                ChatText = normalized,
                TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            }, cancellationToken).ConfigureAwait(false);
            return ChatSendResult.Ok();
        }
        catch (OperationCanceledException)
        {
            return ChatSendResult.Fail("Chat message was canceled.");
        }
        catch
        {
            return ChatSendResult.Fail("The connection to the controller was lost.");
        }
    }

    /// <summary>
    /// Sends a local file from this host to the connected controller using encrypted file-chunk
    /// packets. The controller must accept the offer first and saves the file in its receive folder.
    /// </summary>
    public async Task<FileTransferResult> SendFileAsync(
        string localPath,
        IProgress<FileTransferProgress>? progress,
        CancellationToken cancellationToken,
        string? clipboardGroup = null,
        bool clipboardLast = false)
    {
        if (_viewOnly)
        {
            return FileTransferResult.Fail("File transfer is disabled in view-only sessions.");
        }

        if (string.IsNullOrWhiteSpace(localPath))
        {
            return FileTransferResult.Fail("Choose a file to send.");
        }

        string? normalizedGroup = null;
        if (clipboardGroup is not null)
        {
            if (!Guid.TryParse(clipboardGroup, out var parsedGroup) || parsedGroup == Guid.Empty)
            {
                return FileTransferResult.Fail("The clipboard file group is not valid.");
            }

            normalizedGroup = parsedGroup.ToString("D");
        }

        FileInfo fileInfo;
        try
        {
            fileInfo = new FileInfo(localPath);
            if (!fileInfo.Exists)
            {
                return FileTransferResult.Fail("The file no longer exists.");
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return FileTransferResult.Fail("The file path is not valid.");
        }

        var size = fileInfo.Length;
        if (size < 0 || size > FileTransferRules.MaxFileSize)
        {
            return FileTransferResult.Fail("Files larger than 2 GB are not supported.");
        }

        if (normalizedGroup is not null && size > ClipboardRules.MaxFileBytes)
        {
            return FileTransferResult.Fail($"Clipboard sync skips files larger than {ClipboardRules.MaxFileBytes / (1024 * 1024)} MB.");
        }

        if (_session.IsClosed)
        {
            return FileTransferResult.Fail("The session is not connected.");
        }

        string resumeKey;
        try
        {
            resumeKey = await FileTransferRules.ComputeResumeKeyAsync(fileInfo.FullName, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return FileTransferResult.Fail("Transfer canceled.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return FileTransferResult.Fail("Could not read the file.");
        }

        try
        {
            fileInfo.Refresh();
            if (!fileInfo.Exists || fileInfo.Length != size)
            {
                return FileTransferResult.Fail("The file changed while starting the transfer.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return FileTransferResult.Fail("Could not read the file.");
        }

        if (!_outgoingFileGate.Wait(0))
        {
            return FileTransferResult.Fail("Another file transfer is already in progress.");
        }

        var transferId = Guid.NewGuid();
        var pending = new PendingOutgoingFile(transferId);
        lock (_outgoingFileLock)
        {
            _outgoingFile = pending;
        }

        try
        {
            FileStream stream;
            try
            {
                stream = new FileStream(
                    fileInfo.FullName,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    FileTransferRules.ChunkSize,
                    FileOptions.Asynchronous);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return FileTransferResult.Fail("Could not read the file.");
            }

            using (stream)
            {
                if (stream.Length != size)
                {
                    return FileTransferResult.Fail("The file changed while starting the transfer.");
                }

                if (!await SendSessionControlAsync(new ControlMessage
                {
                    Type = ControlTypes.HostFileStart,
                    TransferId = transferId.ToString("D"),
                    FileName = fileInfo.Name,
                    FileSize = size,
                    ResumeKey = resumeKey,
                    ClipboardGroup = normalizedGroup,
                    ClipboardLast = normalizedGroup is null ? null : clipboardLast,
                }, cancellationToken).ConfigureAwait(false))
                {
                    return cancellationToken.IsCancellationRequested
                        ? FileTransferResult.Fail("Transfer canceled.")
                        : FileTransferResult.Fail("The connection was lost.");
                }

                using (var acceptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    // Controllers may prompt the user for up to 60 s before accepting an offer.
                    acceptCts.CancelAfter(TimeSpan.FromSeconds(75));
                    bool accepted;
                    try
                    {
                        accepted = await pending.Accepted.Task.WaitAsync(acceptCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        await SendHostFileCancelBestEffortAsync(transferId).ConfigureAwait(false);
                        return FileTransferResult.Fail("Transfer canceled.");
                    }
                    catch (OperationCanceledException)
                    {
                        await SendHostFileCancelBestEffortAsync(transferId).ConfigureAwait(false);
                        return FileTransferResult.Fail("The remote PC did not respond to the file offer.");
                    }

                    if (!accepted)
                    {
                        return FileTransferResult.Fail(pending.ErrorMessage ?? "The remote PC declined the file.");
                    }
                }

                var resumeOffset = pending.ResumeOffset;
                if (resumeOffset < 0 || resumeOffset > size)
                {
                    await SendHostFileCancelBestEffortAsync(transferId).ConfigureAwait(false);
                    return FileTransferResult.Fail("The remote PC sent an invalid resume position.");
                }

                if (resumeOffset > 0)
                {
                    try
                    {
                        stream.Seek(resumeOffset, SeekOrigin.Begin);
                    }
                    catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException)
                    {
                        await SendHostFileCancelBestEffortAsync(transferId).ConfigureAwait(false);
                        return FileTransferResult.Fail("Could not read the file.");
                    }
                }

                var resumed = resumeOffset > 0;
                progress?.Report(new FileTransferProgress(fileInfo.Name, resumeOffset, size) { Resumed = resumed });
                var buffer = new byte[FileTransferRules.ChunkSize];
                long offset = resumeOffset;
                var lastReportMs = Environment.TickCount64;

                while (offset < size)
                {
                    while (pending.IsPaused)
                    {
                        if (pending.ErrorMessage is not null)
                        {
                            return FileTransferResult.Fail(pending.ErrorMessage);
                        }

                        if (cancellationToken.IsCancellationRequested)
                        {
                            await SendHostFileCancelBestEffortAsync(transferId).ConfigureAwait(false);
                            return FileTransferResult.Fail("Transfer canceled.");
                        }

                        try
                        {
                            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            await SendHostFileCancelBestEffortAsync(transferId).ConfigureAwait(false);
                            return FileTransferResult.Fail("Transfer canceled.");
                        }
                    }

                    if (pending.ErrorMessage is not null)
                    {
                        return FileTransferResult.Fail(pending.ErrorMessage);
                    }

                    if (cancellationToken.IsCancellationRequested)
                    {
                        await SendHostFileCancelBestEffortAsync(transferId).ConfigureAwait(false);
                        return FileTransferResult.Fail("Transfer canceled.");
                    }

                    var toRead = (int)Math.Min(buffer.Length, size - offset);
                    int read;
                    try
                    {
                        read = await stream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        await SendHostFileCancelBestEffortAsync(transferId).ConfigureAwait(false);
                        return FileTransferResult.Fail("Transfer canceled.");
                    }
                    catch (IOException)
                    {
                        await SendHostFileCancelBestEffortAsync(transferId).ConfigureAwait(false);
                        return FileTransferResult.Fail("Could not read the file.");
                    }

                    if (read <= 0)
                    {
                        await SendHostFileCancelBestEffortAsync(transferId).ConfigureAwait(false);
                        return FileTransferResult.Fail("The file changed during the transfer.");
                    }

                    var chunk = new FileChunkPacket
                    {
                        TransferId = transferId,
                        Offset = offset,
                        Data = buffer.AsSpan(0, read).ToArray(),
                    };

                    if (!await SendFileChunkAsync(chunk, cancellationToken).ConfigureAwait(false))
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            await SendHostFileCancelBestEffortAsync(transferId).ConfigureAwait(false);
                            return FileTransferResult.Fail("Transfer canceled.");
                        }

                        return FileTransferResult.Fail("The connection was lost.");
                    }

                    offset += read;
                    var now = Environment.TickCount64;
                    if (offset >= size || now - lastReportMs >= 100)
                    {
                        lastReportMs = now;
                        progress?.Report(new FileTransferProgress(fileInfo.Name, offset, size) { Resumed = resumed });
                    }
                }

                if (!await SendSessionControlAsync(new ControlMessage
                {
                    Type = ControlTypes.HostFileComplete,
                    TransferId = transferId.ToString("D"),
                    FileSize = size,
                }, cancellationToken).ConfigureAwait(false))
                {
                    return FileTransferResult.Fail("The connection was lost.");
                }

                using var doneCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                doneCts.CancelAfter(TimeSpan.FromSeconds(30));
                try
                {
                    return await pending.Finished.Task.WaitAsync(doneCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    await SendHostFileCancelBestEffortAsync(transferId).ConfigureAwait(false);
                    return FileTransferResult.Fail("Transfer canceled.");
                }
                catch (OperationCanceledException)
                {
                    await SendHostFileCancelBestEffortAsync(transferId).ConfigureAwait(false);
                    return FileTransferResult.Fail("The remote PC did not confirm the transfer.");
                }
            }
        }
        finally
        {
            lock (_outgoingFileLock)
            {
                if (ReferenceEquals(_outgoingFile, pending))
                {
                    _outgoingFile = null;
                }
            }

            _outgoingFileGate.Release();
        }
    }

    /// <summary>
    /// Pauses or resumes the active host-to-controller file send between chunks. Returns false
    /// when no outgoing host file transfer is active.
    /// </summary>
    public bool SetOutgoingFilePaused(bool paused)
    {
        lock (_outgoingFileLock)
        {
            var pending = _outgoingFile;
            if (pending is null)
            {
                return false;
            }

            pending.IsPaused = paused;
            return true;
        }
    }

    private async Task<bool> SendSessionControlAsync(ControlMessage message, CancellationToken cancellationToken)
    {
        if (_session.IsClosed)
        {
            return false;
        }

        try
        {
            await _session.SendControlAsync(message, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    private async Task<bool> SendFileChunkAsync(FileChunkPacket chunk, CancellationToken cancellationToken)
    {
        if (_session.IsClosed)
        {
            return false;
        }

        try
        {
            await _session.SendFileChunkAsync(chunk, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    private async Task SendHostFileCancelBestEffortAsync(Guid transferId)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _session.SendControlAsync(new ControlMessage
            {
                Type = ControlTypes.HostFileCancel,
                TransferId = transferId.ToString("D"),
            }, cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best effort.
        }
    }

    private void CompletePendingOutgoingFile(ControlMessage message)
    {
        if (!Guid.TryParse(message.TransferId, out var transferId))
        {
            return;
        }

        PendingOutgoingFile? pending;
        lock (_outgoingFileLock)
        {
            pending = _outgoingFile is { } current && current.Id == transferId ? current : null;
        }

        if (pending is null)
        {
            return;
        }

        switch (message.Type)
        {
            case ControlTypes.HostFileAccept:
                pending.ResumeOffset = Math.Max(0, message.ResumeOffset ?? 0);
                pending.Accepted.TrySetResult(true);
                break;

            case ControlTypes.HostFileReject:
                pending.Fail(string.IsNullOrWhiteSpace(message.Message)
                    ? "The remote PC declined the file."
                    : message.Message!);
                break;

            case ControlTypes.HostFileDone:
                pending.Finished.TrySetResult(FileTransferResult.Ok(message.FileName, pending.ResumeOffset > 0));
                break;

            case ControlTypes.HostFileError:
                pending.Fail(string.IsNullOrWhiteSpace(message.Message)
                    ? "The remote PC could not receive the file."
                    : message.Message!);
                break;
        }
    }

    private void FailPendingOutgoingFile(string error)
    {
        PendingOutgoingFile? pending;
        lock (_outgoingFileLock)
        {
            pending = _outgoingFile;
        }

        pending?.Fail(error);
    }

    private sealed class PendingOutgoingFile
    {
        private volatile string? _error;

        public PendingOutgoingFile(Guid id)
        {
            Id = id;
        }

        public Guid Id { get; }

        public long ResumeOffset { get; set; }

        private volatile bool _paused;

        public bool IsPaused
        {
            get => _paused;
            set => _paused = value;
        }

        public TaskCompletionSource<bool> Accepted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<FileTransferResult> Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string? ErrorMessage => _error;

        public void Fail(string error)
        {
            _error = error;
            Accepted.TrySetResult(false);
            Finished.TrySetResult(FileTransferResult.Fail(error));
        }
    }

    private async Task SendSessionInfoAsync(CancellationToken ct)
    {
        List<DisplayInfo> displays;
        lock (_streamGate)
        {
            displays = _displays.ToList();
        }

        await _session.SendControlAsync(new ControlMessage
        {
            Type = ControlTypes.SessionInfo,
            HostName = _hostName,
            Platform = _platform,
            Version = _version,
            ProtocolVersion = SessionHandshake.ProtocolVersion,
            ViewOnly = _viewOnly,
            SupportsClipboard = !_viewOnly,
            SupportsFileTransfer = !_viewOnly,
            SupportsAudio = _audioSupported,
            AudioCodec = _audioSupported && _controllerSupportsAdpcmAudio ? AudioAdpcmCodec.CodecAdpcm : null,
            Displays = displays,
        }, ct).ConfigureAwait(false);
        _infoSent.TrySetResult();
    }

    private static bool DisplaysEqual(IReadOnlyList<DisplayInfo> first, IReadOnlyList<DisplayInfo> second)
    {
        if (first.Count != second.Count)
        {
            return false;
        }

        for (var i = 0; i < first.Count; i++)
        {
            var a = first[i];
            var b = second[i];
            if (a.Index != b.Index ||
                a.Name != b.Name ||
                a.X != b.X ||
                a.Y != b.Y ||
                a.Width != b.Width ||
                a.Height != b.Height ||
                a.Primary != b.Primary)
            {
                return false;
            }
        }

        return true;
    }

    private async Task RefreshDisplaysIfChangedAsync(CancellationToken ct)
    {
        IReadOnlyList<DisplayInfo> latest;
        try
        {
            latest = _capture.GetDisplays();
        }
        catch
        {
            return;
        }

        if (latest.Count == 0)
        {
            return;
        }

        var changed = false;
        lock (_streamGate)
        {
            if (!DisplaysEqual(_displays, latest))
            {
                var selectedIndex = _selectedDisplay;
                _displays = latest;
                _selectedDisplay = Math.Clamp(selectedIndex, 0, _displays.Count - 1);
                _streamRevision++;
                changed = true;
            }
        }

        if (!changed)
        {
            return;
        }

        try
        {
            await SendSessionInfoAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // A failed layout update should not end the session.
        }
    }

    private async Task AudioLoopAsync(ChannelReader<byte[]> reader, CancellationToken ct)
    {
        try
        {
            await _infoSent.Task.WaitAsync(ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                var chunk = await reader.ReadAsync(ct).ConfigureAwait(false);
                if (!AudioRules.IsValidChunk(chunk))
                {
                    continue;
                }

                if (_controllerSupportsAdpcmAudio)
                {
                    await _session.SendAudioAdpcmAsync(AudioAdpcmCodec.EncodeChunk(chunk), ct).ConfigureAwait(false);
                }
                else
                {
                    await _session.SendAudioAsync(chunk, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Session is ending.
        }
        catch (ChannelClosedException)
        {
            // Session is ending.
        }
        catch
        {
            // Transport failures end the session through the receive loop.
        }
    }

    private void SelectDisplay(int index)
    {
        lock (_streamGate)
        {
            if (index < 0 || index >= _displays.Count)
            {
                return;
            }

            _selectedDisplay = index;
            _streamRevision++;
        }
    }

    private void ApplyStreamSettings(ControlMessage message)
    {
        lock (_streamGate)
        {
            if (message.Quality is int quality)
            {
                _quality = Math.Clamp(quality, 20, 95);
            }

            if (message.MaxFps is int fps)
            {
                _maxFps = Math.Clamp(fps, 1, 30);
            }

            if (message.Scale is double scale && double.IsFinite(scale))
            {
                _scale = Math.Clamp(scale, 0.25, 1.0);
            }

            if (message.Paused is bool paused)
            {
                _paused = paused;
            }

            _streamRevision++;
        }
    }

    private DisplayInfo? GetSelectedDisplay()
    {
        lock (_streamGate)
        {
            return _displays.Count == 0 ? null : _displays[Math.Clamp(_selectedDisplay, 0, _displays.Count - 1)];
        }
    }

    private async Task VideoLoopAsync(CancellationToken ct)
    {
        try
        {
            await _infoSent.Task.WaitAsync(ct).ConfigureAwait(false);

            var frameId = 0;
            long lastHash = 0;
            var hasLastHash = false;
            var lastRevision = -1L;
            var lastDisplayRefreshMs = Environment.TickCount64;
            var secureDesktopActive = false;
            var hasCheckedSecureDesktop = false;
            var lastSecureDesktopCheckMs = 0L;
            var secureDesktopState = _capture as ISecureDesktopState;

            while (!ct.IsCancellationRequested)
            {
                var nowMs = Environment.TickCount64;
                if (secureDesktopState is not null && (!hasCheckedSecureDesktop || nowMs - lastSecureDesktopCheckMs >= 250))
                {
                    hasCheckedSecureDesktop = true;
                    lastSecureDesktopCheckMs = nowMs;
                    bool active;
                    try
                    {
                        active = secureDesktopState.IsSecureDesktopActive;
                    }
                    catch
                    {
                        active = false;
                    }

                    if (active != secureDesktopActive)
                    {
                        secureDesktopActive = active;
                        await SendSessionControlAsync(
                            new ControlMessage
                            {
                                Type = ControlTypes.Notice,
                                Message = active ? SecureDesktopActiveNotice : SecureDesktopEndedNotice,
                            },
                            ct).ConfigureAwait(false);
                    }
                }

                if (secureDesktopActive)
                {
                    await Task.Delay(100, ct).ConfigureAwait(false);
                    continue;
                }

                if (nowMs - lastDisplayRefreshMs >= 2_000)
                {
                    lastDisplayRefreshMs = nowMs;
                    await RefreshDisplaysIfChangedAsync(ct).ConfigureAwait(false);
                }

                DisplayInfo? display;
                int quality;
                int maxFps;
                double scale;
                bool paused;
                long revision;

                lock (_streamGate)
                {
                    display = _displays.Count == 0 ? null : _displays[Math.Clamp(_selectedDisplay, 0, _displays.Count - 1)];
                    quality = _quality;
                    maxFps = _maxFps;
                    scale = _scale;
                    paused = _paused;
                    revision = _streamRevision;
                }

                if (paused || display is null)
                {
                    await Task.Delay(100, ct).ConfigureAwait(false);
                    continue;
                }

                if (revision != lastRevision)
                {
                    hasLastHash = false;
                    lastRevision = revision;
                }

                var frameStart = Stopwatch.GetTimestamp();
                CapturedScreen? captured = null;
                try
                {
                    captured = _capture.Capture(display, quality, scale, includeCursor: true);
                }
                catch
                {
                    // A transient capture failure must not end the session.
                }

                if (captured is not null && (!hasLastHash || captured.FrameHash != lastHash))
                {
                    hasLastHash = true;
                    lastHash = captured.FrameHash;
                    frameId++;

                    var frame = new VideoFramePacket
                    {
                        Width = captured.Width,
                        Height = captured.Height,
                        X = captured.X,
                        Y = captured.Y,
                        FrameId = frameId,
                        TimestampMs = Environment.TickCount64,
                        Data = captured.Jpeg,
                    };

                    try
                    {
                        await _session.SendVideoFrameAsync(frame, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch
                    {
                        // Transport is gone; the receive loop will notice and end the session.
                        break;
                    }
                }

                var interval = TimeSpan.FromMilliseconds(1000.0 / Math.Clamp(maxFps, 1, 30));
                var remaining = interval - Stopwatch.GetElapsedTime(frameStart);
                if (remaining > TimeSpan.FromMilliseconds(4))
                {
                    await Task.Delay(remaining, ct).ConfigureAwait(false);
                }
                else if (captured is null)
                {
                    // Do not spin if capture keeps failing quickly.
                    await Task.Delay(50, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Session is ending.
        }
        catch
        {
            // Never let a pump fault escape as an unobserved exception.
        }
    }

    private async Task ClipboardLoopAsync(CancellationToken ct)
    {
        if (_viewOnly)
        {
            return;
        }

        try
        {
            var lastChangeToken = _clipboard.ChangeToken;
            var initial = ClipboardRules.Read(_clipboard);
            if (initial is not null)
            {
                lock (_clipboardGate)
                {
                    _clipboardSignature = initial.Signature;
                }
            }

            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(700, ct).ConfigureAwait(false);

                var currentToken = _clipboard.ChangeToken;
                if (currentToken is long token && lastChangeToken == token)
                {
                    continue;
                }

                var content = ClipboardRules.Read(_clipboard);
                if (content is null)
                {
                    lastChangeToken = currentToken;
                    continue;
                }

                var shouldSend = false;
                var deferred = false;
                lock (_clipboardGate)
                {
                    if (content.Signature != _clipboardSignature)
                    {
                        if (Environment.TickCount64 - _clipboardAppliedAtMs <= 1500)
                        {
                            // A stale read racing with a controller clipboard apply; ignore it and retry after the window.
                            deferred = true;
                        }
                        else
                        {
                            _clipboardSignature = content.Signature;
                            shouldSend = true;
                        }
                    }
                }

                if (!deferred)
                {
                    lastChangeToken = currentToken;
                }

                if (shouldSend && !await SendLocalClipboardAsync(content, ct).ConfigureAwait(false))
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Session is ending.
        }
        catch
        {
            // Ignore clipboard polling failures.
        }
    }

    private async Task<bool> SendLocalClipboardAsync(ClipboardContent content, CancellationToken ct)
    {
        try
        {
            if (content.Text is not null)
            {
                var text = content.Text.Length > MaxClipboardChars ? content.Text[..MaxClipboardChars] : content.Text;
                await _session.SendClipboardAsync(text, ct).ConfigureAwait(false);
                return true;
            }

            if (content.ImagePng is not null)
            {
                await _session.SendClipboardImageAsync(content.ImagePng, ct).ConfigureAwait(false);
                return true;
            }

            if (content.Files.Length > 0)
            {
                await SendClipboardFilesAsync(content.Files, ct).ConfigureAwait(false);
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private async Task SendClipboardFilesAsync(IReadOnlyList<string> files, CancellationToken ct)
    {
        if (files.Count == 0 || !await _clipboardFileSendGate.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            var group = Guid.NewGuid().ToString("D");
            for (var i = 0; i < files.Count; i++)
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                await SendFileAsync(files[i], null, ct, group, clipboardLast: i == files.Count - 1).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Session is ending.
        }
        finally
        {
            _clipboardFileSendGate.Release();
        }
    }

    private async Task AnswerClipboardGetAsync(CancellationToken ct)
    {
        var content = ClipboardRules.Read(_clipboard);
        if (content is null)
        {
            return;
        }

        try
        {
            if (content.Text is not null)
            {
                var text = content.Text.Length > MaxClipboardChars ? content.Text[..MaxClipboardChars] : content.Text;
                await _session.SendClipboardAsync(text, ct).ConfigureAwait(false);
                return;
            }

            if (content.ImagePng is not null)
            {
                await _session.SendClipboardImageAsync(content.ImagePng, ct).ConfigureAwait(false);
                return;
            }

            if (content.Files.Length > 0)
            {
                lock (_clipboardGate)
                {
                    _clipboardSignature = content.Signature;
                }

                var files = content.Files;
                // Sending files awaits controller accept/done controls, so it must run off the receive loop.
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await SendClipboardFilesAsync(files, ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Best effort clipboard sync.
                    }
                }, CancellationToken.None);
            }
        }
        catch (OperationCanceledException)
        {
            // Session is ending.
        }
        catch
        {
            // Transport failures are observed by the receive loop.
        }
    }

    private void ApplyClipboardFromController(string text)
    {
        if (_viewOnly)
        {
            return;
        }

        if (text.Length > MaxClipboardChars)
        {
            text = text[..MaxClipboardChars];
        }

        lock (_clipboardGate)
        {
            _clipboardSignature = ClipboardRules.TextSignature(text);
            _clipboardAppliedAtMs = Environment.TickCount64;
            try
            {
                _clipboard.SetText(text);
            }
            catch
            {
                // Best effort.
            }
        }
    }

    private void ApplyClipboardImageFromController(byte[] png)
    {
        if (_viewOnly || !ClipboardRules.IsValidImage(png))
        {
            return;
        }

        lock (_clipboardGate)
        {
            _clipboardSignature = ClipboardRules.ImageSignature(png);
            _clipboardAppliedAtMs = Environment.TickCount64;
            try
            {
                _clipboard.SetImagePng(png);
            }
            catch
            {
                // Best effort.
            }
        }
    }

    private void ApplyClipboardFilesFromController(IReadOnlyList<string> paths)
    {
        if (_viewOnly || paths.Count == 0)
        {
            return;
        }

        lock (_clipboardGate)
        {
            _clipboardSignature = ClipboardRules.FilesSignature(paths);
            _clipboardAppliedAtMs = Environment.TickCount64;
            try
            {
                _clipboard.SetFiles(paths);
            }
            catch
            {
                // Best effort.
            }
        }
    }

    private async Task HandleFileStartAsync(ControlMessage message, CancellationToken ct)
    {
        if (!Guid.TryParse(message.TransferId, out var transferId) || transferId == Guid.Empty)
        {
            return;
        }

        if (_viewOnly)
        {
            await SendFileErrorAsync(transferId, "File transfer is disabled in view-only sessions.", ct).ConfigureAwait(false);
            return;
        }

        if (HasIncomingTransfer())
        {
            await SendFileErrorAsync(transferId, "Another file transfer is already in progress on the host.", ct).ConfigureAwait(false);
            return;
        }

        if (message.FileSize is not long size || size < 0 || size > FileTransferRules.MaxFileSize)
        {
            await SendFileErrorAsync(transferId, "The file size is not supported (maximum 2 GB).", ct).ConfigureAwait(false);
            return;
        }

        var safeName = FileTransferRules.SanitizeFileName(message.FileName);
        if (safeName.Length == 0)
        {
            await SendFileErrorAsync(transferId, "The file name is not valid.", ct).ConfigureAwait(false);
            return;
        }

        string? resumeKey = null;
        if (!string.IsNullOrEmpty(message.ResumeKey))
        {
            if (!FileTransferRules.TryValidateResumeKey(message.ResumeKey, out var normalizedKey))
            {
                await SendFileErrorAsync(transferId, "The resume key is not valid.", ct).ConfigureAwait(false);
                return;
            }

            resumeKey = normalizedKey;
        }

        string? clipboardGroup = null;
        var clipboardLast = false;
        if (!string.IsNullOrEmpty(message.ClipboardGroup))
        {
            if (!Guid.TryParse(message.ClipboardGroup, out var parsedGroup) || parsedGroup == Guid.Empty)
            {
                await SendFileErrorAsync(transferId, "The clipboard file group is not valid.", ct).ConfigureAwait(false);
                return;
            }

            if (size > ClipboardRules.MaxFileBytes)
            {
                await SendFileErrorAsync(
                    transferId,
                    $"Clipboard sync skips files larger than {ClipboardRules.MaxFileBytes / (1024 * 1024)} MB.",
                    ct).ConfigureAwait(false);
                return;
            }

            clipboardGroup = parsedGroup.ToString("D");
            clipboardLast = message.ClipboardLast ?? false;
            string? groupError = null;
            var nowMs = Environment.TickCount64;
            lock (_clipboardFileGroupsLock)
            {
                PruneClipboardGroupsLocked(nowMs);
                if (_clipboardFileGroups.TryGetValue(clipboardGroup, out var batch))
                {
                    if (batch.Paths.Count >= ClipboardRules.MaxFiles)
                    {
                        groupError = $"Clipboard sync supports at most {ClipboardRules.MaxFiles} files at a time.";
                    }
                    else if (batch.TotalBytes + size > ClipboardRules.MaxFilesTotalBytes)
                    {
                        groupError = $"Clipboard sync skips more than {ClipboardRules.MaxFilesTotalBytes / (1024 * 1024)} MB of files at a time.";
                    }
                }
                else if (_clipboardFileGroups.Count >= MaxPendingClipboardGroups)
                {
                    groupError = "Too many clipboard file batches are already in progress.";
                }
                else if (_clipboardGroupTimestamps.Count >= MaxClipboardGroupsPerWindow)
                {
                    groupError = "Too many clipboard file batches received. Wait a moment and try again.";
                }
                else
                {
                    _clipboardGroupTimestamps.Enqueue(nowMs);
                }
            }

            if (groupError is not null)
            {
                await SendFileErrorAsync(transferId, groupError, ct).ConfigureAwait(false);
                return;
            }
        }

        if (clipboardGroup is null && !_autoAcceptIncomingFiles)
        {
            if (_requestFileOffer is null)
            {
                await SendFileErrorAsync(transferId, "Incoming file transfers require approval on the host.", ct).ConfigureAwait(false);
                return;
            }

            long resumeOffset = 0;
            if (resumeKey is not null)
            {
                try
                {
                    resumeOffset = FileTransferRules.InspectResumableOffset(_receiveDirectory, resumeKey, size);
                }
                catch
                {
                    resumeOffset = 0;
                }
            }

            var prompt = new HostFileOfferPrompt(
                _controllerName,
                transferId,
                safeName,
                size,
                resumeOffset,
                DateTimeOffset.UtcNow + IncomingFileOfferTimeout);
            var pending = new PendingIncomingOffer
            {
                Id = transferId,
                SafeName = safeName,
                Size = size,
                ResumeKey = resumeKey,
                ClipboardGroup = clipboardGroup,
                ClipboardLast = clipboardLast,
                Prompt = prompt,
            };

            var busy = false;
            lock (_incomingOfferGate)
            {
                if (_pendingIncomingOffer is not null || _incomingFiles.Count > 0)
                {
                    busy = true;
                }
                else
                {
                    _pendingIncomingOffer = pending;
                }
            }

            if (busy)
            {
                prompt.Cancel();
                await SendFileErrorAsync(transferId, "Another file transfer is already in progress on the host.", ct).ConfigureAwait(false);
                return;
            }

            _ = Task.Run(() => ResolveIncomingFileOfferAsync(pending, ct), CancellationToken.None);
            return;
        }

        await AcceptIncomingFileAsync(transferId, safeName, size, resumeKey, clipboardGroup, clipboardLast, ct).ConfigureAwait(false);
    }

    private bool HasIncomingTransfer()
    {
        lock (_incomingOfferGate)
        {
            return _pendingIncomingOffer is not null || !_incomingFiles.IsEmpty;
        }
    }

    private async Task ResolveIncomingFileOfferAsync(PendingIncomingOffer pending, CancellationToken ct)
    {
        var accepted = false;
        var timedOut = false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, pending.Cancellation.Token);
        timeout.CancelAfter(IncomingFileOfferTimeout);
        try
        {
            var handler = _requestFileOffer;
            if (handler is not null)
            {
                accepted = await handler(pending.Prompt, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            timedOut = !ct.IsCancellationRequested && !pending.Cancellation.IsCancellationRequested;
            accepted = false;
        }
        catch
        {
            accepted = false;
        }

        if (!pending.Prompt.IsCompleted)
        {
            pending.Prompt.Cancel();
        }

        try
        {
            if (accepted && !pending.Cancellation.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                if (pending.Prompt.AutoAcceptForSession)
                {
                    _autoAcceptIncomingFiles = true;
                }

                await AcceptIncomingFileAsync(
                    pending.Id,
                    pending.SafeName,
                    pending.Size,
                    pending.ResumeKey,
                    pending.ClipboardGroup,
                    pending.ClipboardLast,
                    ct).ConfigureAwait(false);
            }
            else if (!ct.IsCancellationRequested)
            {
                var message = timedOut
                    ? "The file offer timed out."
                    : pending.Prompt.IsCompleted && !pending.Cancellation.IsCancellationRequested
                        ? "The file transfer was declined."
                        : "The file transfer was canceled.";
                if (!pending.Cancellation.IsCancellationRequested)
                {
                    await SendFileErrorAsync(pending.Id, message, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Session ended while waiting for the decision or sending the reply.
        }
        catch
        {
            // Transport failures are observed by the receive loop.
        }
        finally
        {
            lock (_incomingOfferGate)
            {
                if (ReferenceEquals(_pendingIncomingOffer, pending))
                {
                    _pendingIncomingOffer = null;
                }
            }

            pending.DisposeCancellation();
        }
    }

    private async Task AcceptIncomingFileAsync(
        Guid transferId,
        string safeName,
        long size,
        string? resumeKey,
        string? clipboardGroup,
        bool clipboardLast,
        CancellationToken ct)
    {
        IncomingFile incoming;
        try
        {
            if (resumeKey is not null)
            {
                var (stream, offset) = FileTransferRules.OpenResumablePartial(_receiveDirectory, resumeKey, size);
                incoming = new IncomingFile
                {
                    Id = transferId,
                    FileName = safeName,
                    ResumeKey = resumeKey,
                    PartialPath = FileTransferRules.GetPartialPath(_receiveDirectory, resumeKey),
                    Size = size,
                    Stream = stream,
                    Received = offset,
                    WasResumed = offset > 0,
                    ClipboardGroup = clipboardGroup,
                    ClipboardLast = clipboardLast,
                };
            }
            else
            {
                var (stream, savedName, path) = FileTransferRules.CreateUniqueReceiveFile(_receiveDirectory, safeName);
                incoming = new IncomingFile
                {
                    Id = transferId,
                    FileName = savedName,
                    Path = path,
                    Size = size,
                    Stream = stream,
                    ClipboardGroup = clipboardGroup,
                    ClipboardLast = clipboardLast,
                };
            }
        }
        catch
        {
            await SendFileErrorAsync(transferId, "The host could not create the file in its receive folder.", ct).ConfigureAwait(false);
            return;
        }

        _incomingFiles[transferId] = incoming;
        await _session.SendControlAsync(new ControlMessage
        {
            Type = ControlTypes.FileAccept,
            TransferId = transferId.ToString("D"),
            FileName = incoming.FileName,
            ResumeOffset = incoming.Received,
        }, ct).ConfigureAwait(false);
    }

    private async Task HandleFileChunkAsync(FileChunkPacket chunk, CancellationToken ct)
    {
        if (!_incomingFiles.TryGetValue(chunk.TransferId, out var incoming))
        {
            // Unknown or already-cancelled transfer: ignore stray chunks.
            return;
        }

        if (chunk.Offset != incoming.Received)
        {
            await FailIncomingAsync(incoming, "The file data arrived out of order.", ct).ConfigureAwait(false);
            return;
        }

        if (incoming.Received + chunk.Data.Length > incoming.Size)
        {
            await FailIncomingAsync(incoming, "The file was larger than announced.", ct).ConfigureAwait(false);
            return;
        }

        try
        {
            await incoming.Stream.WriteAsync(chunk.Data, ct).ConfigureAwait(false);
            incoming.Received += chunk.Data.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            await FailIncomingAsync(incoming, "The host could not write the file.", ct).ConfigureAwait(false);
        }
    }

    private async Task HandleFileCompleteAsync(ControlMessage message, CancellationToken ct)
    {
        if (!Guid.TryParse(message.TransferId, out var transferId) || !_incomingFiles.TryGetValue(transferId, out var incoming))
        {
            return;
        }

        if (incoming.Received != incoming.Size)
        {
            await FailIncomingAsync(incoming, "The file size did not match the announcement.", ct).ConfigureAwait(false);
            return;
        }

        var finalName = incoming.FileName;
        var finalPath = incoming.Path;
        try
        {
            await incoming.Stream.FlushAsync(ct).ConfigureAwait(false);
            await incoming.Stream.DisposeAsync().ConfigureAwait(false);
            if (incoming.ResumeKey is not null)
            {
                var partialPath = incoming.PartialPath ?? FileTransferRules.GetPartialPath(_receiveDirectory, incoming.ResumeKey);
                if (!await FileTransferRules.VerifyResumeKeyAsync(partialPath, incoming.ResumeKey, ct).ConfigureAwait(false))
                {
                    FileTransferRules.DiscardResumablePartial(_receiveDirectory, incoming.ResumeKey);
                    incoming.MarkClosed();
                    ClearIncomingClipboardGroup(incoming.ClipboardGroup);
                    _incomingFiles.TryRemove(transferId, out _);
                    await SendFileErrorAsync(transferId, "The file contents did not match the resume checksum.", ct).ConfigureAwait(false);
                    return;
                }

                var (savedName, savedPath) = FileTransferRules.FinalizeResumablePartial(
                    _receiveDirectory,
                    incoming.ResumeKey,
                    incoming.FileName);
                finalName = savedName;
                finalPath = savedPath;
            }

            incoming.MarkClosed();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            await FailIncomingAsync(incoming, "The host could not finish writing the file.", ct).ConfigureAwait(false);
            return;
        }

        _incomingFiles.TryRemove(transferId, out _);

        string[]? clipboardFiles = null;
        if (incoming.ClipboardGroup is not null && !string.IsNullOrEmpty(finalPath))
        {
            lock (_clipboardFileGroupsLock)
            {
                if (!_clipboardFileGroups.TryGetValue(incoming.ClipboardGroup, out var batch))
                {
                    batch = new ClipboardFileBatch();
                    _clipboardFileGroups[incoming.ClipboardGroup] = batch;
                }

                batch.Paths.Add(finalPath!);
                batch.TotalBytes += incoming.Size;
                if (incoming.ClipboardLast)
                {
                    clipboardFiles = batch.Paths.ToArray();
                    _clipboardFileGroups.Remove(incoming.ClipboardGroup);
                }
            }
        }

        await _session.SendControlAsync(new ControlMessage
        {
            Type = ControlTypes.FileDone,
            TransferId = transferId.ToString("D"),
            FileName = finalName,
            FileSize = incoming.Size,
        }, ct).ConfigureAwait(false);

        if (clipboardFiles is not null && !_viewOnly)
        {
            ApplyClipboardFilesFromController(clipboardFiles);
        }
    }

    private void HandleFileCancel(ControlMessage message)
    {
        if (!Guid.TryParse(message.TransferId, out var transferId))
        {
            return;
        }

        PendingIncomingOffer? pending = null;
        lock (_incomingOfferGate)
        {
            if (_pendingIncomingOffer is { } current && current.Id == transferId)
            {
                pending = current;
            }
        }

        if (pending is not null)
        {
            pending.TryCancel();
            pending.Prompt.Cancel();
            lock (_incomingOfferGate)
            {
                if (ReferenceEquals(_pendingIncomingOffer, pending))
                {
                    _pendingIncomingOffer = null;
                }
            }

            return;
        }

        if (_incomingFiles.TryRemove(transferId, out var incoming))
        {
            ClearIncomingClipboardGroup(incoming.ClipboardGroup);
            incoming.CancelAndPreserve();
        }
    }

    private async Task FailIncomingAsync(IncomingFile incoming, string error, CancellationToken ct)
    {
        ClearIncomingClipboardGroup(incoming.ClipboardGroup);
        if (_incomingFiles.TryRemove(incoming.Id, out _))
        {
            incoming.AbortAndDelete();
        }

        await SendFileErrorAsync(incoming.Id, error, ct).ConfigureAwait(false);
    }

    private Task SendFileErrorAsync(Guid transferId, string error, CancellationToken ct) =>
        _session.SendControlAsync(new ControlMessage
        {
            Type = ControlTypes.FileError,
            TransferId = transferId.ToString("D"),
            Message = error,
        }, ct);

    private void CleanupIncomingFiles()
    {
        PendingIncomingOffer? pending;
        lock (_incomingOfferGate)
        {
            pending = _pendingIncomingOffer;
            _pendingIncomingOffer = null;
        }

        if (pending is not null)
        {
            pending.TryCancel();
            pending.Prompt.Cancel();
        }

        foreach (var incoming in _incomingFiles.Values)
        {
            incoming.CancelAndPreserve();
        }

        _incomingFiles.Clear();
        lock (_clipboardFileGroupsLock)
        {
            _clipboardFileGroups.Clear();
            _clipboardGroupTimestamps.Clear();
        }
    }

    private void ClearIncomingClipboardGroup(string? group)
    {
        if (group is null)
        {
            return;
        }

        lock (_clipboardFileGroupsLock)
        {
            _clipboardFileGroups.Remove(group);
        }
    }

    private void PruneClipboardGroupsLocked(long nowMs)
    {
        List<string>? expired = null;
        foreach (var (key, batch) in _clipboardFileGroups)
        {
            if (nowMs - batch.CreatedAtMs > ClipboardGroupTtlMs)
            {
                (expired ??= []).Add(key);
            }
        }

        if (expired is not null)
        {
            foreach (var key in expired)
            {
                _clipboardFileGroups.Remove(key);
            }
        }

        while (_clipboardGroupTimestamps.Count > 0 && nowMs - _clipboardGroupTimestamps.Peek() > ClipboardGroupRateWindowMs)
        {
            _clipboardGroupTimestamps.Dequeue();
        }
    }

    private sealed class ClipboardFileBatch
    {
        public long CreatedAtMs { get; } = Environment.TickCount64;
        public List<string> Paths { get; } = [];
        public long TotalBytes { get; set; }
    }

    private sealed class PendingIncomingOffer
    {
        private readonly object _cancelGate = new();
        private bool _disposed;

        public required Guid Id { get; init; }
        public required string SafeName { get; init; }
        public required long Size { get; init; }
        public string? ResumeKey { get; init; }
        public string? ClipboardGroup { get; init; }
        public bool ClipboardLast { get; init; }
        public required HostFileOfferPrompt Prompt { get; init; }
        public CancellationTokenSource Cancellation { get; } = new();

        public void TryCancel()
        {
            lock (_cancelGate)
            {
                if (!_disposed)
                {
                    Cancellation.Cancel();
                }
            }
        }

        public void DisposeCancellation()
        {
            lock (_cancelGate)
            {
                if (!_disposed)
                {
                    _disposed = true;
                    Cancellation.Dispose();
                }
            }
        }
    }

    private sealed class IncomingFile
    {
        private bool _closed;

        public required Guid Id { get; init; }
        public required string FileName { get; init; }
        public string? Path { get; init; }
        public string? ResumeKey { get; init; }
        public string? PartialPath { get; init; }
        public required long Size { get; init; }
        public required FileStream Stream { get; init; }
        public long Received { get; set; }
        public bool WasResumed { get; init; }
        public string? ClipboardGroup { get; init; }
        public bool ClipboardLast { get; init; }

        public void MarkClosed() => _closed = true;

        public void AbortAndDelete()
        {
            if (_closed)
            {
                return;
            }

            _closed = true;

            try
            {
                Stream.Dispose();
            }
            catch
            {
                // ignored
            }

            DeleteFile(PartialPath);
            DeleteFile(Path);
        }

        /// <summary>Keeps staged resumable partials for a later retry; deletes non-resumable or empty partials.</summary>
        public void CancelAndPreserve()
        {
            if (_closed)
            {
                return;
            }

            _closed = true;

            try
            {
                Stream.Dispose();
            }
            catch
            {
                // ignored
            }

            if (ResumeKey is not null)
            {
                if (Received <= 0)
                {
                    DeleteFile(PartialPath);
                }
            }
            else
            {
                DeleteFile(Path);
            }
        }

        private static void DeleteFile(string? path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // Best effort partial-file cleanup.
            }
        }
    }

    private static void SafeInput(Action action)
    {
        try
        {
            action();
        }
        catch
        {
            // Input injection failure (e.g. UIPI-blocked elevated window) must not end the session.
        }
    }
}
